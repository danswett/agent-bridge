namespace AgentBridge.App.Core;

// #7004: whether this app may be quit for an update another profile's app is installing, or why
// not, in plain words. Nothing typed is ever cut: anything a session card would lose (HasDraft),
// an answer, reply or stop still on its way, or another editable surface the caller names (Launch
// or Settings open, say) keeps it open. Names no session, so the reason can be shown and logged in
// the other profile.
public static class UpdateQuit
{
    public static string? Refusal(IEnumerable<SessionCardViewModel> cards, Deliveries deliveries, IEnumerable<string>? open = null) =>
        Refusal(cards, [deliveries], open);

    // Every machine's deliveries: an answer on its way to another machine is cut by a quit too.
    public static string? Refusal(IEnumerable<SessionCardViewModel> cards, IEnumerable<Deliveries> deliveries, IEnumerable<string>? open = null)
    {
        if (cards.Any(c => c.HasDraft)) { return "a reply or an answer is being written in it"; }
        if (deliveries.Any(d => d.AnyOnItsWay)) { return "an answer or reply in it is still on its way"; }
        return open?.FirstOrDefault();
    }
}
