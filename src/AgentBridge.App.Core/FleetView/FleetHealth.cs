using System.Globalization;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.FleetView;

// The lines under a Fleet card's Health word (ui.md §6.6.1 rule 3), from the machine's load record on the end-to-end channel:
// Figures "CPU 38% · 9.1 GB free of 32 GB", a figure the host did not send left out, never shown as 0; Note, the measurement in
// words, with its age from the record (never a timer of the app's); Greyed while the figures are the last ones measured.
public sealed record FleetHealthLines(string? Figures, string? Note, bool Greyed)
{
    public static readonly FleetHealthLines None = new(null, null, false);
}

public static class FleetHealth
{
    const double Gb = 1024d * 1024 * 1024;

    public static FleetHealthLines Lines(MachineLoad? load, DateTimeOffset now, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        if (load is null) { return FleetHealthLines.None; }
        var state = load.State;
        // The record's own age past the record's own limit, as the PWA's bars read it: still no timer.
        if (state is MachineLoadState.Fresh or MachineLoadState.Partial && load.AgeMs > load.StaleAfterMs) { state = MachineLoadState.Stale; }
        if (state == MachineLoadState.Unavailable) { return new(null, "Can't be measured on this machine", false); }
        culture ??= CultureInfo.CurrentCulture;
        var figures = Figures(load, culture);
        // An age reaching back before year 1 (the wire allows 2^53 ms) is no age to say.
        var age = load.AgeMs is long ms && ms >= 0 && ms <= (now - DateTimeOffset.MinValue).TotalMilliseconds
            ? MessageTime.Label(now.AddMilliseconds(-ms), now, zone ?? TimeZoneInfo.Local, culture)
            : null;
        if (state == MachineLoadState.Stale) { return new(figures, age is null ? "Not measured recently" : $"Last measured {age}", figures is not null); }
        var updated = age is null ? null : $"Updated {age}";
        if (state == MachineLoadState.Fresh) { return new(figures, updated, false); }
        var measured = load.Sessions.Count(s => s.State == SessionLoadState.Fresh);
        var partial = load.Sessions.Count > measured ? $"Partial · {measured} of {load.Sessions.Count} sessions measured" : "Partial";
        return new(figures, updated is null ? partial : $"{partial} · {updated}", false);
    }

    // The widest figures and note a card can show, one under the other: kept, unseen, under the lines so the card is that tall from
    // the first frame, wrapping as they would, and a refresh moves nothing (rule 14).
    public static string Reserve(CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var at = new DateTime(2026, 12, 28, 22, 58, 0);
        var most = Size((long)(888.8 * Gb), culture);
        return $"CPU 100% · {most} free of {most}\n"
            + $"Partial · 999 of 999 sessions measured · Updated {at.ToString("MMM d, yyyy", culture)}, {at.ToString("t", culture)}";
    }

    static string? Figures(MachineLoad load, CultureInfo culture)
    {
        var parts = new List<string>(2);
        if (load.Cpu?.Percent is double cpu && cpu is >= 0 and <= 100)
        {
            parts.Add($"CPU {Math.Round(cpu, MidpointRounding.AwayFromZero).ToString(culture)}%");
        }
        if (load.Memory?.AvailableBytes is long free && free >= 0)
        {
            parts.Add(load.Memory.TotalBytes is long total && total >= free && total > 0 ? $"{Size(free, culture)} free of {Size(total, culture)}" : $"{Size(free, culture)} free");
        }
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    // Whole gigabytes as a whole ("32 GB"), anything else to a tenth ("9.1 GB"): the units Windows shows memory in.
    static string Size(long bytes, CultureInfo culture)
    {
        var gb = Math.Round(bytes / Gb, 1, MidpointRounding.AwayFromZero);
        return $"{gb.ToString(gb == Math.Floor(gb) ? "0" : "0.0", culture)} GB";
    }
}
