using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

// #8392: a sent bubble drawn while its host reconnects asks for its images once the host can answer.
public sealed class SentThumbnailAskTests
{
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_card_runs_what_waits_for_its_host_once_the_host_can_send_thumbnails_and_never_after_disposal()
    {
        await using var host = new FakeHost();
        host.Capabilities.Add(ThumbnailProtocol.Capability);
        await using var connection = host.Connect(start: false);
        var ctx = new CardContext { Host = connection, Deliveries = new Deliveries(connection, new LockedDispatcher()), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities };
        var card = new SessionCardViewModel(Make.Session(), ctx);
        try
        {
            var ran = 0;
            var stopped = 0;
            using var waiting = card.WhenThumbnailsAskable(() => ran++);
            card.WhenThumbnailsAskable(() => stopped++).Dispose();
            Assert.Null(card.AskThumbnail("@x"));
            Assert.Equal(0, ran);

            host.Start();
            connection.Start();
            await Wait.UntilAsync(() => connection.State == LinkState.Connected && ran == 1, "asked once connected");
            Assert.Equal(0, stopped);

            var now = 0;
            using var _ = card.WhenThumbnailsAskable(() => now++);
            Assert.Equal(1, now);
            Assert.Equal(1, ran);
        }
        finally { card.Detach(); }
    }

    // Copilot on #8690: a wait disposed by an earlier listener of the same reconnect notification never runs.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_wait_disposed_during_the_reconnect_notification_never_runs()
    {
        await using var host = new FakeHost();
        host.Capabilities.Add(ThumbnailProtocol.Capability);
        await using var connection = host.Connect(start: false);
        var ctx = new CardContext { Host = connection, Deliveries = new Deliveries(connection, new LockedDispatcher()), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities };
        var card = new SessionCardViewModel(Make.Session(), ctx);
        try
        {
            IDisposable? later = null;
            var first = 0;
            var after = 0;
            using var earlier = card.WhenThumbnailsAskable(() => { first++; later?.Dispose(); });
            later = card.WhenThumbnailsAskable(() => after++);

            host.Start();
            connection.Start();
            await Wait.UntilAsync(() => connection.State == LinkState.Connected && first == 1, "the earlier wait ran");
            Assert.Equal(0, after);
        }
        finally { card.Detach(); }
    }

    // Copilot on #8687: a disposal or a second notification on another thread, landing between a notification's look and
    // its claim, never lets the wait run after disposal or twice.
    [Fact]
    public void A_wait_disposed_between_a_notifications_look_and_its_claim_never_runs()
    {
        var ran = 0;
        var unsubscribed = 0;
        var wait = new SessionCardViewModel.OnceWait(() => true, () => ran++, () => unsubscribed++);
        SessionCardViewModel.OnceWait.AfterLook.Value = wait.Dispose;
        try { wait.Notify(); }
        finally { SessionCardViewModel.OnceWait.AfterLook.Value = null; }
        Assert.Equal(0, ran);
        Assert.Equal(1, unsubscribed);
    }

    [Fact]
    public void Two_notifications_that_both_look_before_either_claims_run_the_wait_once()
    {
        var ran = 0;
        var wait = new SessionCardViewModel.OnceWait(() => true, () => ran++, () => { });
        SessionCardViewModel.OnceWait.AfterLook.Value = () => { SessionCardViewModel.OnceWait.AfterLook.Value = null; wait.Notify(); };
        try { wait.Notify(); }
        finally { SessionCardViewModel.OnceWait.AfterLook.Value = null; }
        Assert.Equal(1, ran);
    }
}