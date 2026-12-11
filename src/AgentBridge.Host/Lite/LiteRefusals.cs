namespace AgentBridge.Host.Lite;

internal enum LiteRefusalCause
{
    State, Question, Journal, ReplayFull, TargetCap, Rate, Off, Trust, Envelope,
    Target, Replay, Authority, Composer, QueueHeld, StatusFull, Lane, Delivery, Other
}

internal static class LiteRefusals
{
    public static LiteRefusalCause Cause(string code) => code switch
    {
        LiteCodes.Busy => LiteRefusalCause.State,
        LiteReceiver.Rate => LiteRefusalCause.Rate,
        LiteReceiver.Off => LiteRefusalCause.Off,
        LiteReceiver.NotSameAccount or LiteReceiver.NotPeer or LiteReceiver.Sender or LiteReceiver.AddMismatch => LiteRefusalCause.Trust,
        LiteReceiver.Malformed => LiteRefusalCause.Envelope,
        LiteReceiver.Target or LiteCodes.NoSuchSession or LiteCodes.SessionResolutionIncomplete => LiteRefusalCause.Target,
        LiteReceiver.Replay or LiteCodes.RequestReused => LiteRefusalCause.Replay,
        LiteCodes.ClaimUnavailable => LiteRefusalCause.Journal,
        LiteCodes.NotReplyTarget => LiteRefusalCause.Authority,
        LiteCodes.ComposerNotEmpty => LiteRefusalCause.Composer,
        LiteCodes.QueueHeld => LiteRefusalCause.QueueHeld,
        LiteCodes.StatusFull => LiteRefusalCause.StatusFull,
        LiteCodes.LaneStopped => LiteRefusalCause.Lane,
        LiteReceiver.DeliveryFailed => LiteRefusalCause.Delivery,
        _ => LiteRefusalCause.Other,
    };

    public static void Log(Action<string>? log, string? target, string? request, LiteRefusalCause cause) =>
        log?.Invoke($"lite refused: target={Id(target)} request={Id(request)} cause={cause}");

    static string Id(string? value) => value is { Length: > 0 and <= 80 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? value : "-";
}
