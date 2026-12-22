namespace AgentBridge.Quality;

// One thing a case offers the installed copy, and what must then be true. Feed is the folder of
// the lab's output the feed override is pointed at; Version is which of the lab's versions it
// carries ("n", "next", or none). Expect: the copy reaches that version, or stays on (or returns
// to) the one it was on. App and Window say whether the app's version and its window are judged:
// neither is while the app is closed, and a window in the tray is not there to be gone. Timed:
// whether the owner's 5 s limits apply; they do not where the lab itself ended the host, or where
// a version is tried and given up. Before: what the harness stages first, by fixed name.
internal sealed record UpdateLabOffer(string Name, string Feed, string Version, string Expect = UpdateLabOffer.Reach,
    bool App = true, bool Window = true, bool Timed = true, IReadOnlyList<string>? Before = null, int WaitSeconds = 0)
{
    public const string Reach = "reach", Stay = "stay";
}

// A case of the update lab (#8399): the main path, or one fault staged from outside the product.
// Every case is judged against the TARGET, the owner's rules in #8397, by the same probe. KnownGaps
// are the failures expected of today's product, as "<offer>:<kind>" (UpdateLabVerdict's kinds):
// a run that fails only in those ways is a known gap, not a surprise, and one that fails in any
// other way is a fail. Today and Target say both in words, for the report.
internal sealed record UpdateLabCase(string Name, string Stages, IReadOnlyList<UpdateLabOffer> Offers,
    IReadOnlyList<string> KnownGaps, string Today, string Target);

internal static class UpdateLabCases
{
    public const string Main = "main";
    // Standings: a verdict set beside what was expected of today's product.
    public const string KnownGap = "known-gap", GapClosed = "gap-closed";

    // A real switch takes longer than 5 s today: the app stops the host, hands over to an installer
    // and starts again (#6698 measured 64 to 278 s offline). Step 4 of #8397 is what closes it.
    static string[] Slow(params string[] offers) => [.. offers.SelectMany(o => new[] { $"{o}:host-away", $"{o}:window-gone" })];
    const string SlowToday = " Each switch is longer than 5 s (#6698).";

    static readonly UpdateLabOffer N = new("n", "n", "n"), Next = new("n+1", "next", "next");

    public static readonly IReadOnlyList<UpdateLabCase> All =
    [
        new(Main, "Nothing: N is offered, then N+1, and the copy is only watched.", [N, Next], Slow("n", "n+1"),
            "Both updates arrive untouched." + SlowToday,
            "Both arrive untouched, the host away at most 5 s and the window gone at most 5 s, each on its own (D8)."),
        new("app-closed", "The app's process is ended before N is offered (the lab cannot press Quit in the tray); the host keeps running.",
            [N with { App = false, Window = false, Before = ["end-app"] }, Next with { App = false, Window = false }],
            ["n:never-reached", "n:host-away", "n+1:host-away"],
            "Nothing happens: only the app's window process checks, downloads and installs (audit C2).",
            "The host reaches N and N+1 with the app closed (R8: the supervisor owns updates, not the window)."),
        new("host-killed", "N is offered and, once its package is in the packages folder, the host's process is ended from outside.",
            [N with { Timed = false, Before = ["end-host-when-downloaded"] }, Next], Slow("n+1"),
            "The app starts the host again on its next one-minute look and then installs N." + SlowToday,
            "The host comes back by itself and N still completes; N+1 then arrives within the limits (R5)."),
        new("damaged-package", "A copy of N's feed whose package bytes were changed after the feed was written is offered, then a good N+1.",
            [new("damaged", "damaged", "n", UpdateLabOffer.Stay, Before: ["damage-feed"], WaitSeconds: 300), Next], Slow("n+1"),
            "The app refuses a package that does not match its feed's checksum, stays up on its version and takes N+1." + SlowToday,
            "The damaged package is refused with host and window up throughout, and the next good one is taken within the limits."),
        new("feed-away", "The feed override names a folder that is not there; three minutes later N's feed appears in that same folder.",
            [new("none", "later", "", UpdateLabOffer.Stay, WaitSeconds: 180), new("n", "later", "n", Before: ["fill-feed"], WaitSeconds: 2400)], Slow("n"),
            "Nothing is lost, but a feed that comes back is only looked at again on the 30-minute check." + SlowToday,
            "The copy stays up while the feed is away and takes N by itself once it is back (the reconcile of design point 6)."),
        new("in-tray", "The window is closed to the tray before N is offered; the app's process stays.",
            [N with { Window = false, Before = ["to-tray"] }, Next with { Window = false }], ["n:host-away", "n+1:host-away"],
            "The app installs from the tray and comes back in the tray." + SlowToday,
            "Applied at once, since the window is not in front (D4), the host away at most 5 s."),
        new("leftover-package", "Half of N's package, under its real name, is in the packages folder before N is offered.",
            [N with { Before = ["plant-partial-package"] }, Next], Slow("n", "n+1"),
            "The app deletes a package that does not match before it downloads." + SlowToday,
            "Nothing an interrupted update left behind blocks a later one (R5)."),
        new("leftover-record", "The record an install writes while it holds the host (host.update.json) is in the profile folder before N is offered.",
            [N with { Before = ["plant-install-record"] }, Next], ["n:never-reached", .. Slow("n", "n+1")],
            "The record's presence refuses every install as already under way until the app is next started.",
            "Nothing an interrupted update left behind blocks a later one (R5): the record is read once and removed."),
        new("bad-release", "N is repacked from the candidate's own files with the host's assembly overwritten, so that version's host exits at once; then a good N+1.",
            [new("bad", "bad", "n", UpdateLabOffer.Stay, Timed: false, WaitSeconds: 900), Next], ["bad:moved", "bad:still-away", .. Slow("n+1")],
            "The machine is left on the bad version with no host: there is no proof of health and no way back (audit C4).",
            "The switch is a trial (R4): the copy returns to the version that worked by itself, and then takes the good N+1."),
    ];

    public static UpdateLabCase Find(string name) => All.FirstOrDefault(c => c.Name == name)
        ?? throw new ArgumentException($"case must be one of {string.Join(", ", All.Select(c => c.Name))}, not '{name}'.");

    // Where a verdict stands against today's product. A pass in a case with known gaps means a gap
    // has closed and the expectation is out of date: said, never a failure, or the redesign landing
    // would be what the lab blocks.
    public static string Standing(UpdateLabCase @case, UpdateLabResult result) => result.Verdict switch
    {
        UpdateLabVerdict.Invalid => UpdateLabVerdict.Invalid,
        UpdateLabVerdict.Pass => @case.KnownGaps.Count == 0 ? UpdateLabVerdict.Pass : GapClosed,
        _ => result.Kinds.Count > 0 && result.Kinds.All(@case.KnownGaps.Contains) ? KnownGap : UpdateLabVerdict.Fail,
    };

    // The known gaps this run did not show: closed, or not reached because an earlier offer failed.
    public static IReadOnlyList<string> Unseen(UpdateLabCase @case, UpdateLabResult result) =>
        result.Verdict == UpdateLabVerdict.Invalid ? [] : [.. @case.KnownGaps.Except(result.Kinds)];
}
