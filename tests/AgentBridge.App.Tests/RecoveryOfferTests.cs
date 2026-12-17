using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Xunit;

public sealed class RecoveryOfferTests
{
    [Fact]
    public void Recovery_waits_for_a_foreground_ready_window_and_is_offered_only_once()
    {
        var previous = new PreviousRun(true, "1.2.3");
        var offer = new RecoveryOffer(previous);
        Assert.Null(offer.Take(isForeground: false, dialogReady: true));
        Assert.Null(offer.Take(isForeground: true, dialogReady: false));
        Assert.Same(previous, offer.Take(isForeground: true, dialogReady: true));
        Assert.Null(offer.Take(isForeground: true, dialogReady: true));
    }

    [Fact]
    public void A_clean_or_missing_previous_run_never_offers_a_report()
    {
        Assert.Null(new RecoveryOffer(new PreviousRun(false)).Take(true, true));
        Assert.Null(new RecoveryOffer(null).Take(true, true));
    }

    [Fact]
    public void Recovery_waits_for_the_relay_and_retries_an_offer_that_could_not_open()
    {
        var previous = new PreviousRun(true, "1.2.3");
        var availability = FeedbackAvailability.NoRelay;
        var offer = new RecoveryOffer(previous, () => availability);
        Assert.Null(offer.Take(true, true));
        availability = FeedbackAvailability.RelayNotAccepting;
        Assert.Null(offer.Take(true, true));
        availability = FeedbackAvailability.Available;
        Assert.Same(previous, offer.Take(true, true));
        offer.Retry(previous);
        Assert.Null(offer.Take(true, false));
        Assert.Same(previous, offer.Take(true, true));
        Assert.Null(offer.Take(true, true));
    }

    [Theory]
    [InlineData(FeedbackAvailability.NoRecipientKey)]
    [InlineData(FeedbackAvailability.UploadOff)]
    public void Recovery_can_explain_why_sending_is_disabled(FeedbackAvailability availability)
    {
        Assert.NotNull(new RecoveryOffer(new PreviousRun(true), () => availability).Take(true, true));
    }
}
