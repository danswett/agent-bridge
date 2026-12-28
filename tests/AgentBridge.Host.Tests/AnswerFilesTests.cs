using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Xunit;

// Files with a session.answer (#695 S1): staged as a reply's, named once in the answer's words, and
// only from the files this peer sent for it.
public sealed class AnswerFilesTests : IDisposable
{
    const string Peer = "phone";
    readonly string staging = Path.Combine(Path.GetTempPath(), "abaf-" + Guid.NewGuid().ToString("N"));
    readonly AttachmentStore store;
    readonly AnswerFiles files;
    readonly List<AnswerRequest> sent = [];

    public AnswerFilesTests()
    {
        store = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        files = new AnswerFiles(store);
    }

    public void Dispose()
    {
        store.Dispose();
        if (Directory.Exists(staging)) { Directory.Delete(staging, true); }
    }

    static Question Asked(QuestionKind kind = QuestionKind.Form, params Field[] fields) =>
        new() { Id = "q1", Kind = kind, Message = "Which?", Fields = fields, AskedAt = DateTimeOffset.UnixEpoch };

    static Field Text(string name) => new() { Name = name, Type = FieldType.Text };

    static AnswerRequest Answer(string? text, params string[] ids) =>
        new() { Id = "s", Question = "q1", Request = Guid.NewGuid().ToString(), Text = text, Attachments = [.. ids.Select(id => new AttachmentRef { Id = id })] };

    string Upload(string peer = Peer, string name = "notes.txt")
    {
        var bytes = "# plan\n"u8.ToArray();
        var id = Guid.NewGuid().ToString();
        store.Start(peer, new AttachmentStart { Attachment = id, Name = name, Size = bytes.Length, Sha256 = Attachments.Base64Url(SHA256.HashData(bytes)) });
        store.Chunk(peer, new AttachmentChunk { Attachment = id, Offset = 0, Data = Convert.ToBase64String(bytes) });
        return id;
    }

    Task<AnswerResult> Send(AnswerRequest request, Question? asked, AnswerOutcome outcome = AnswerOutcome.Delivered) =>
        files.SendAsync(Peer, request, asked, r => { sent.Add(r); return Task.FromResult(new AnswerResult(outcome, outcome == AnswerOutcome.Delivered ? null : "not typed")); });

    static string[] Named(string text) => [.. text.Split('\n').Where(l => l.StartsWith(AnswerFiles.Line, StringComparison.Ordinal)).Select(l => l[AnswerFiles.Line.Length..])];

    [Fact]
    public async Task A_written_answer_names_each_staged_file_once_on_its_own_line_after_the_words()
    {
        var (a, b) = (Upload(), Upload(name: "b.txt"));

        var result = await Send(Answer("Use these", a, b), Asked());

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        var typed = Assert.Single(sent);
        Assert.Null(typed.Attachments);
        Assert.StartsWith("Use these\n" + AnswerFiles.Line, typed.Text);
        var paths = Named(typed.Text!);
        Assert.Equal(2, paths.Length);
        Assert.All(paths, p => Assert.Equal("# plan\n", File.ReadAllText(p)));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task A_form_with_one_text_box_has_the_files_named_in_that_box()
    {
        var a = Upload();
        var request = Answer(null, a) with { Fields = new Dictionary<string, JsonElement> { ["why"] = JsonSerializer.SerializeToElement("see file") } };

        Assert.Equal(AnswerOutcome.Delivered, (await Send(request, Asked(QuestionKind.Form, Text("why")))).Outcome);

        var value = Assert.Single(sent).Fields!["why"].GetString()!;
        Assert.StartsWith("see file\n" + AnswerFiles.Line, value);
        Assert.Single(Named(value));
    }

    [Fact]
    public async Task A_resend_under_the_same_request_sends_the_same_words_and_claims_nothing_again()
    {
        var request = Answer("Use this", Upload());

        await Send(request, Asked());
        var again = await Send(request, Asked());

        Assert.Equal(AnswerOutcome.Delivered, again.Outcome);
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0].Text, sent[1].Text);
        Assert.Single(Directory.GetFiles(staging, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_resend_under_the_same_request_with_other_words_is_refused_and_nothing_is_typed()
    {
        var request = Answer("Use this", Upload());

        await Send(request, Asked());
        var again = await Send(request with { Text = "Other words" }, Asked());

        Assert.Equal(AnswerOutcome.Refused, again.Outcome);
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_resend_under_the_same_request_with_other_field_values_is_refused_and_nothing_is_typed()
    {
        static Dictionary<string, JsonElement> Why(string v) => new() { ["why"] = JsonSerializer.SerializeToElement(v) };
        var request = Answer(null, Upload()) with { Fields = Why("a") };
        var asked = Asked(QuestionKind.Form, Text("why"));

        await Send(request, asked);
        var again = await Send(request with { Fields = Why("b") }, asked);

        Assert.Equal(AnswerOutcome.Refused, again.Outcome);
        Assert.Single(sent);
    }

    [Fact]
    public async Task Another_peers_file_or_one_already_sent_is_refused_and_nothing_is_typed()
    {
        var foreign = await Send(Answer("x", Upload(peer: "laptop")), Asked());
        var used = Upload();
        await Send(Answer("first", used), Asked());
        var reused = await Send(Answer("second", used), Asked());

        Assert.Equal(AnswerOutcome.Refused, foreign.Outcome);
        Assert.Equal(AnswerOutcome.Refused, reused.Outcome);
        Assert.Contains("went with an earlier reply", reused.Reason);
        Assert.Single(sent);
    }

    [Theory]
    [InlineData("approval")]
    [InlineData("choices")]
    [InlineData("two boxes")]
    public async Task A_question_with_no_one_place_for_words_is_refused_and_its_files_stay_for_a_reply(string shape)
    {
        var a = Upload();
        var asked = shape switch
        {
            "approval" => Asked(QuestionKind.Approval),
            "choices" => Asked(QuestionKind.Form, new Field { Name = "pick", Type = FieldType.Choice, Options = [new("a", "a")] }),
            _ => Asked(QuestionKind.Form, Text("one"), Text("two")),
        };

        var result = await Send(Answer("x", a), asked);

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(AnswerFiles.NoText, result.Reason);
        Assert.Empty(sent);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task An_answer_not_typed_releases_its_files_for_another_try()
    {
        var a = Upload();

        var refused = await Send(Answer("x", a), Asked(), AnswerOutcome.Refused);

        Assert.Equal(AnswerOutcome.Refused, refused.Outcome);
        Assert.Empty(Directory.GetFiles(staging, "*", SearchOption.AllDirectories));
        Assert.Equal(AnswerOutcome.Delivered, (await Send(Answer("x", a), Asked())).Outcome);
    }

    [Fact]
    public async Task An_answer_to_a_question_no_longer_asked_is_stale_and_claims_nothing()
    {
        var a = Upload();

        var result = await Send(Answer("x", a), Asked() with { Id = "q2" });

        Assert.Equal(AnswerOutcome.Stale, result.Outcome);
        Assert.Empty(sent);
        Assert.Equal(1, store.Count);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("session")]
    [InlineData("question")]
    public async Task A_resend_from_another_peer_session_or_question_is_refused_and_not_replayed(string other)
    {
        var request = Answer("Use this", Upload());
        await Send(request, Asked());

        var again = other switch
        {
            "peer" => await files.SendAsync("laptop", request, Asked(), r => { sent.Add(r); return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); }),
            "session" => await Send(request with { Id = "s2" }, Asked()),
            _ => await Send(request with { Question = "q2" }, Asked() with { Id = "q2" }),
        };

        Assert.Equal(AnswerOutcome.Refused, again.Outcome);
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_queued_answer_uses_its_files_up_and_a_resend_replays_it()
    {
        var a = Upload();
        var request = Answer("x", a);

        Assert.Equal(AnswerOutcome.Queued, (await Send(request, Asked(), AnswerOutcome.Queued)).Outcome);
        await Send(request, Asked());

        Assert.Equal(0, store.Count);
        Assert.Equal(sent[0].Text, sent[1].Text);
        Assert.True(File.Exists(Named(sent[0].Text!)[0]));
    }

    [Fact]
    public async Task Two_sends_of_one_request_at_once_type_the_same_words_and_neither_is_refused()
    {
        var request = Answer("Use this", Upload());
        var gate = new TaskCompletionSource();
        Task<AnswerResult> Slow() => files.SendAsync(Peer, request, Asked(), async r => { sent.Add(r); await gate.Task; return new AnswerResult(AnswerOutcome.Delivered); });

        var (first, second) = (Slow(), Slow());
        gate.SetResult();

        Assert.All(await Task.WhenAll(first, second), r => Assert.Equal(AnswerOutcome.Delivered, r.Outcome));
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0].Text, sent[1].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_of_files_alone_names_them_where_the_words_would_go(bool form)
    {
        var a = Upload();
        var asked = form ? Asked(QuestionKind.Form, Text("why") with { Required = true }) : Asked();

        Assert.Equal(AnswerOutcome.Delivered, (await Send(Answer(form ? null : "", a), asked)).Outcome);

        var typed = Assert.Single(sent);
        var value = form ? typed.Fields!["why"].GetString()! : typed.Text!;
        Assert.StartsWith(AnswerFiles.Line, value);
        Assert.Single(Named(value));
    }

    [Fact]
    public async Task Files_are_staged_under_a_folder_with_a_space_by_its_full_name()
    {
        var spaced = Path.Combine(staging, "with space");
        using var spacedStore = new AttachmentStore(new AttachmentOptions { StagingRoot = spaced }, sweep: false);
        var bytes = "# plan\n"u8.ToArray();
        var id = Guid.NewGuid().ToString();
        spacedStore.Start(Peer, new AttachmentStart { Attachment = id, Name = "n.txt", Size = bytes.Length, Sha256 = Attachments.Base64Url(SHA256.HashData(bytes)) });
        spacedStore.Chunk(Peer, new AttachmentChunk { Attachment = id, Offset = 0, Data = Convert.ToBase64String(bytes) });

        var result = await new AnswerFiles(spacedStore).SendAsync(Peer, Answer("x", id), Asked(), r => { sent.Add(r); return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); });

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.StartsWith(spaced, Named(Assert.Single(sent).Text!)[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_cut_question_is_answered_as_the_whole_one_its_digest_names_and_another_digest_is_refused()
    {
        var whole = Asked(QuestionKind.Form, Text("why"));
        var cut = whole with { Fields = [], Truncated = true };

        Assert.Same(cut, AnswerFiles.Whole(cut, whole, null));
        Assert.Equal(whole.Fields, AnswerFiles.Whole(cut, whole, QuestionProtocol.Digest(whole))!.Fields);
        Assert.Null(AnswerFiles.Whole(cut, whole, new string('0', 64)));
    }
}