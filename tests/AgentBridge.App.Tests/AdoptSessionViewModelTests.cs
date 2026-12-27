using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using Xunit;

public sealed class AdoptSessionViewModelTests
{
    const string Session = "session-to-adopt";
    readonly FakeTimeProvider time = new();
    readonly List<AgentAdoptRequest> sent = [];
    bool eligible = true;

    static JsonElement Result(AgentAdoptResult answer) => JsonSerializer.SerializeToElement(answer, ProtocolJson.Options);

    AdoptSessionViewModel Make(bool local = true, Func<AgentAdoptRequest, Task<JsonElement>>? send = null) =>
        new(Session, local, () => eligible, request =>
        {
            sent.Add(request);
            return send?.Invoke(request) ?? Task.FromResult(Result(new(request.Session, request.Scope!,
                time.GetUtcNow().AddMinutes(10))));
        }, time);

    [Fact]
    public async Task Only_confirm_after_opening_the_question_can_ask_the_host()
    {
        var model = Make();
        await model.ConfirmAsync();
        model.Open();
        Assert.Equal(AdoptSessionState.Confirming, model.State);
        Assert.Equal(ConfirmChoice.Cancel, model.DefaultChoice);
        Assert.Contains("read", model.ConfirmText);
        Assert.Contains("cannot reply", model.ConfirmText);
        Assert.Empty(sent);

        await model.ConfirmAsync();

        var request = Assert.Single(sent);
        Assert.Equal((Session, AgentProtocol.ScopeRead), (request.Session, request.Scope));
        Assert.Equal(AdoptSessionState.Waiting, model.State);
        Assert.Contains("Allowed", model.StatusText);
    }

    [Fact]
    public async Task Cancelling_discards_the_confirmation_and_a_stray_confirm_grants_nothing()
    {
        var model = Make();
        model.Open(AgentProtocol.ScopeReadReply);
        model.Cancel();
        await model.ConfirmAsync();
        Assert.Equal(AdoptSessionState.Idle, model.State);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_remote_or_no_longer_eligible_session_never_sends_an_adoption()
    {
        var remote = Make(local: false);
        Assert.False(remote.Available);
        remote.Open();
        await remote.ConfirmAsync();
        Assert.Empty(sent);

        var model = Make();
        model.Open();
        eligible = false;
        model.Refresh();
        Assert.False(model.CanConfirm);
        await model.ConfirmAsync();
        eligible = true;
        await model.ConfirmAsync();
        Assert.Empty(sent);
        Assert.Equal(AdoptSessionState.Refused, model.State);
    }

    [Fact]
    public async Task The_confirmed_scope_cannot_be_changed_by_another_open_press()
    {
        var model = Make();
        model.Open(AgentProtocol.ScopeReadReply);
        var words = model.ConfirmText;
        model.Open(AgentProtocol.ScopeRead);
        Assert.Equal(words, model.ConfirmText);
        Assert.Contains("reply", words);
        Assert.Contains("cannot launch", words);
        await model.ConfirmAsync();
        Assert.Equal(AgentProtocol.ScopeReadReply, Assert.Single(sent).Scope);
    }

    [Fact]
    public async Task Launch_scope_confirm_text_says_it_can_launch()
    {
        var model = Make();
        model.Open(AgentProtocol.ScopeReadReplyLaunch);
        Assert.Contains("launch", model.ConfirmText);
        Assert.DoesNotContain("cannot", model.ConfirmText);
        await model.ConfirmAsync();
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, Assert.Single(sent).Scope);
    }

    [Fact]
    public async Task Scopes_beyond_launch_are_never_offered()
    {
        var model = Make();
        Assert.Throws<ArgumentException>(() => model.Open("admin"));
        await model.ConfirmAsync();
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Repeated_presses_while_sending_or_waiting_never_send_twice()
    {
        var reply = new TaskCompletionSource<JsonElement>();
        var model = Make(send: _ => reply.Task);
        model.Open();
        var confirming = model.ConfirmAsync();
        Assert.Equal(AdoptSessionState.Adopting, model.State);
        model.Cancel();
        model.Open();
        await model.ConfirmAsync();
        reply.SetResult(Result(new(Session, AgentProtocol.ScopeRead, time.GetUtcNow().AddMinutes(2))));
        await confirming;
        model.Open();
        await model.ConfirmAsync();
        Assert.Single(sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_refusal_and_lost_answers_are_different_and_never_show_exception_text(bool refused)
    {
        var model = Make(send: _ => Task.FromException<JsonElement>(
            refused ? new HostErrorException("private host detail") : new IOException("private transport detail")));
        model.Open();
        await model.ConfirmAsync();
        Assert.Equal(refused ? AdoptSessionState.Refused : AdoptSessionState.Unconfirmed, model.State);
        Assert.DoesNotContain("private", model.StatusText);
        Assert.NotEmpty(model.StatusText);
        await model.ConfirmAsync();
        Assert.Single(sent);
    }

    [Theory]
    [InlineData("another-session", AgentProtocol.ScopeRead)]
    [InlineData(Session, AgentProtocol.ScopeReadReply)]
    public async Task An_answer_for_another_session_or_scope_is_not_success(string session, string scope)
    {
        var model = Make(send: _ => Task.FromResult(Result(new(session, scope, time.GetUtcNow().AddMinutes(1)))));
        model.Open();
        await model.ConfirmAsync();
        Assert.Equal(AdoptSessionState.Unconfirmed, model.State);
    }

    [Fact]
    public async Task The_hosts_deadline_is_used_without_claiming_whether_a_credential_was_collected()
    {
        var expires = time.GetUtcNow().AddMinutes(2);
        var model = Make(send: _ => Task.FromResult(Result(new(Session, AgentProtocol.ScopeRead, expires))));
        model.Open();
        await model.ConfirmAsync();
        Assert.Equal(expires, model.ExpiresAt);
        Assert.Contains("claim status is unknown", model.StatusText);
        Assert.DoesNotContain("Waiting for the session", model.StatusText);
        time.Advance(TimeSpan.FromMinutes(2));
        model.Refresh();
        Assert.Equal(AdoptSessionState.Expired, model.State);
        Assert.Contains("expired", model.StatusText);
        Assert.Contains("host's reported deadline", model.StatusText);
        Assert.DoesNotContain("adoption window", model.StatusText);
        Assert.Contains("valid credential", model.StatusText);
        Assert.Single(sent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"session\":\"session-to-adopt\",\"scope\":\"read\",\"expiresAt\":null}")]
    [InlineData("{\"session\":\"session-to-adopt\",\"scope\":\"read\",\"expiresAt\":42}")]
    [InlineData("{\"session\":\"session-to-adopt\",\"scope\":\"read\",\"expiresAt\":\"not-a-time\"}")]
    [InlineData("{\"session\":\"session-to-adopt\",\"scope\":\"read\"}")]
    public async Task Unusable_success_results_are_unconfirmed_and_do_not_fault_confirmation(string json)
    {
        var model = Make(send: _ => Task.FromResult(json.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(json)));
        model.Open();
        await model.ConfirmAsync();
        Assert.Equal(AdoptSessionState.Unconfirmed, model.State);
        Assert.Null(model.ExpiresAt);
        Assert.DoesNotContain("not-a-time", model.StatusText);
        await model.ConfirmAsync();
        Assert.Single(sent);
    }
}
