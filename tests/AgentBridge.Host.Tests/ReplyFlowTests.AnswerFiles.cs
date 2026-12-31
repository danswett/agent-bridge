using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// session.answer with files through the host (#695 S1): offered only beside sessions.attach, named in the
// answer the answerer types, and refused, never dropped, by a host that cannot take them.
public sealed partial class ReplyFlowTests
{
    sealed class AnswerRecorder : ISessionAnswerer
    {
        public List<AnswerRequest> Answers { get; } = [];
        public bool Available => true;

        public Task<AnswerResult> AnswerAsync(AnswerRequest request, CancellationToken cancellationToken = default, DeliveryWatch? watch = null,
            IEscapedConfirmation? confirmed = null, string? sender = null)
        {
            Answers.Add(request);
            return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered));
        }
    }

    async Task AskForTextAsync()
    {
        Fixture.Append(events, Copilot.ToolStart("q9", "ask_user", new
        {
            message = "What should I call it?",
            requestedSchema = new { properties = new { name = new { type = "string" } }, required = new[] { "name" } },
        }, second++));
        await source.RefreshAsync();
    }

    [Fact]
    public async Task Answers_take_files_only_where_the_host_takes_attachments()
    {
        using var store = Store();
        Serve(new AnswerRecorder(), Replier(), store);
        var ch = await OpenAsync();
        Assert.Contains(Capabilities.SessionsAnswerAttach, await CapabilitiesAsync(ch));

        Serve(new AnswerRecorder(), Replier());
        Assert.DoesNotContain(Capabilities.SessionsAnswerAttach, await CapabilitiesAsync(ch));
    }

    [Fact]
    public async Task An_answer_with_a_file_reaches_the_answerer_with_the_file_named_in_its_text_box()
    {
        using var store = Store();
        var answerer = new AnswerRecorder();
        Serve(answerer, Replier(), store);
        await AskForTextAsync();
        var ch = await OpenAsync();
        var a = await UploadAsync(ch, "# plan\n"u8.ToArray(), "plan.md");

        var result = Ok(await ch.RequestAsync(Ops.SessionAnswer, new { id = Id, question = "q9", request = Guid.NewGuid().ToString(), fields = new { name = "Bridge" }, attachments = Files(a) }));

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        var typed = Assert.Single(answerer.Answers);
        Assert.Null(typed.Attachments);
        var value = typed.Fields!["name"].GetString()!;
        Assert.StartsWith("Bridge\n" + AnswerFiles.Line, value);
        Assert.Equal("# plan\n", File.ReadAllText(value[("Bridge\n" + AnswerFiles.Line).Length..]));
    }

    [Fact]
    public async Task A_host_without_an_attachment_store_refuses_an_answer_with_files_and_types_nothing()
    {
        var answerer = new AnswerRecorder();
        Serve(answerer, Replier());
        await AskForTextAsync();
        var ch = await OpenAsync();

        var result = Ok(await ch.RequestAsync(Ops.SessionAnswer, new { id = Id, question = "q9", request = Guid.NewGuid().ToString(), fields = new { name = "Bridge" }, attachments = Files(Guid.NewGuid().ToString()) }));

        Assert.Equal("refused", result.GetProperty("outcome").GetString());
        Assert.Empty(answerer.Answers);
    }
}
