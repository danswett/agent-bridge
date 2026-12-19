using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// R5 (P6b2): what a headless Claude session shows it asks is what its keeper said, while that keeper's connection is open.
public sealed class KeeperQuestionsShownTests
{
    const string Session = "claude-session";
    static readonly Guid Epoch = Guid.Parse("11111111-1111-4111-8111-111111111111");
    static readonly Guid First = Guid.Parse("22222222-2222-4222-8222-222222222222");
    static readonly Guid Second = Guid.Parse("33333333-3333-4333-8333-333333333333");
    static readonly DateTimeOffset T0 = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    static readonly AskedQuestion Approval = new("toolu_1", AskedKind.Approval, "Allow Bash?",
        [new(AskedQuestion.Decision, null, null, AskedType.Choice, [new(AskedQuestion.Allow), new(AskedQuestion.Deny)])], "git push --force origin main");

    static readonly AskedQuestion Form = new("toolu_2", AskedKind.Form, "Two things",
        [
            new("Which branch?", "Branch", null, AskedType.Choice, [new("main", "the default"), new("dev")], AllowOther: true),
            new("Which checks?", null, "Pick any", AskedType.Multi, [new("build"), new("test", "slow")]),
            new("Why?", null, null, AskedType.Text, []),
        ]);

    [Fact]
    public void An_approval_is_the_hosts_own_decision_with_the_call_as_Input()
    {
        var q = KeeperQuestions.Shown(First, Approval, T0);
        Assert.Equal((First.ToString("D"), QuestionKind.Approval, "git push --force origin main", T0), (q.Id, q.Kind, q.Input, q.AskedAt));
        var decision = Assert.Single(q.Fields);
        Assert.Equal("decision", decision.Name);
        Assert.Equal(["approve", "deny"], decision.Options!.Select(o => o.Value));
    }

    [Fact]
    public void A_forms_fields_are_the_keepers_in_its_order_with_option_descriptions_listed_under_the_field()
    {
        var q = KeeperQuestions.Shown(Second, Form, T0);
        Assert.Equal((QuestionKind.Form, "Two things", (string?)null), (q.Kind, q.Message, q.Input));
        Assert.Equal(["Which branch?", "Which checks?", "Why?"], q.Fields.Select(f => f.Name));
        Assert.Equal([FieldType.Choice, FieldType.Multi, FieldType.Text], q.Fields.Select(f => f.Type));
        Assert.Equal(("Branch", "- **main**: the default", true), (q.Fields[0].Title, q.Fields[0].Description, q.Fields[0].AllowOther));
        Assert.Equal(["main", "dev"], q.Fields[0].Options!.Select(o => o.Value));
        Assert.Equal("Pick any\n\n- **test**: slow", q.Fields[1].Description);
        Assert.Null(q.Fields[1].AllowOther);
        Assert.Null(q.Fields[2].Options);
        Assert.All(q.Fields, f => Assert.True(f.Required));
    }

    [Fact]
    public void A_session_shows_its_first_open_question_until_it_closes_and_a_reconnect_keeps_when_it_was_asked()
    {
        var now = T0;
        var questions = new KeeperQuestions(() => now);
        var changed = new List<string>();
        questions.Changed += changed.Add;
        var via = new Chan();
        questions.Open(Session, First, Epoch, "t1", Approval, via);
        now = T0.AddSeconds(5);
        questions.Open(Session, Second, Epoch, "t1", Form, via);
        questions.Open("other", Guid.NewGuid(), Epoch, "t1", Form, via);
        var shown = questions.Showing(Session)!;
        Assert.Equal((First.ToString("D"), 2, T0), (shown.Id, shown.Waiting, shown.AskedAt));

        // Reported again on a new connection (a host restart): still asked when it first was.
        now = T0.AddSeconds(9);
        questions.Open(Session, First, Epoch, "t1", Approval, new Chan());
        Assert.Equal(T0, questions.Showing(Session)!.AskedAt);

        questions.Close(Session, First, Epoch, "other-turn");
        Assert.Equal(First.ToString("D"), questions.Showing(Session)!.Id);
        questions.Close(Session, First, Epoch, "t1");
        var next = questions.Showing(Session)!;
        Assert.Equal((Second.ToString("D"), (int?)null), (next.Id, next.Waiting));
        questions.Close(Session, Second, Epoch, "t1");
        Assert.Null(questions.Showing(Session));
        Assert.Equal(5, changed.Count(c => c == Session));
    }

    [Fact]
    public void A_question_said_on_a_connection_since_closed_is_not_shown_and_its_session_is_told()
    {
        var questions = new KeeperQuestions(() => T0);
        var changed = new List<string>();
        var via = new Chan();
        questions.Open(Session, First, Epoch, "t1", Approval, via);
        questions.Open("unsaid", Second, Epoch, "t1", content: null, via);
        Assert.Null(questions.Showing("unsaid"));
        questions.Changed += changed.Add;
        via.Close();
        Assert.Null(questions.Showing(Session));
        Assert.Contains(Session, changed);
        // The entry stays, so an answer admitted as it went is still settled by the keeper.
        Assert.NotNull(questions.Find(Session, First));
    }

    sealed class Chan : IProtocolChannel
    {
        readonly TaskCompletionSource closed = new();
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public void Close() => closed.SetResult();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
