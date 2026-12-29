using System.Globalization;
using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Core.Updates;

namespace AgentBridge.Host.Core.Watch;

public enum HostHealthRule { Cpu, PendingUpdate }

// R5 notices are for the person only; there is no session or agent recipient.
public sealed record HostHealthNotice(HostHealthRule Rule, TimeSpan InState, bool Final)
{
    public string Text
    {
        get
        {
            var minutes = Math.Floor(InState.TotalMinutes).ToString("0", CultureInfo.InvariantCulture);
            var text = Rule switch
            {
                HostHealthRule.Cpu => $"Host CPU has been at or above 85% for {minutes} minutes.",
                HostHealthRule.PendingUpdate => $"A host update has been pending for {minutes} minutes.",
                _ => throw new InvalidOperationException("Unknown host health rule."),
            };
            return Final ? $"{text} Still stuck; no further reminders." : text;
        }
    }
}

// Pure R5 decision: updates is the pending release returned by IHostUpdates.CheckAsync,
// not the updater itself. No polling, delivery, installation or host action happens here.
public sealed class HostHealthWatch
{
    static readonly WatchSettings Dedupe = new();
    static readonly TimeSpan CpuAfter = TimeSpan.FromMinutes(5), UpdateAfter = TimeSpan.FromMinutes(60);
    // Sample freshness follows fleet-load-limits.json; R5's warning threshold is 85% per session-watch.md.
    static readonly TimeSpan SampleMaxAge = TimeSpan.FromSeconds(30);
    DateTimeOffset? cpuSince;
    DateTimeOffset cpuLast, pendingSince;
    int cpuNotices;
    string? pendingVersion;
    bool updateNoticed;

    // As of the last Evaluate: CPU is still at or above the threshold on a fresh sample, and an update is still pending.
    public bool CpuHigh => cpuSince is not null;
    public bool UpdatePending => !string.IsNullOrWhiteSpace(pendingVersion);

    public IReadOnlyList<HostHealthNotice> Evaluate(ProcessLoadReport? sample, UpdateRelease? updates, DateTimeOffset now)
    {
        var version = updates?.Version;
        if (!string.Equals(pendingVersion, version, StringComparison.Ordinal))
        {
            pendingVersion = version;
            pendingSince = now;
            updateNoticed = false;
        }

        var notices = new List<HostHealthNotice>();
        var fresh = sample is not null && sample.SampledAt <= now && now - sample.SampledAt <= SampleMaxAge;
        if (fresh && sample?.Machine.CpuPercent is { } cpu && double.IsFinite(cpu) && cpu >= 85)
        {
            cpuSince ??= now;
            var duration = now - cpuSince.Value;
            if (duration >= CpuAfter && cpuNotices <= Dedupe.MaxPerEpisode &&
                (cpuNotices == 0 || now - cpuLast >= Dedupe.Repeat))
            {
                notices.Add(new(HostHealthRule.Cpu, duration, cpuNotices == Dedupe.MaxPerEpisode));
                cpuLast = now;
                cpuNotices++;
            }
        }
        else
        {
            cpuSince = null;
            cpuNotices = 0;
        }

        if (!string.IsNullOrWhiteSpace(pendingVersion) && !updateNoticed && now - pendingSince >= UpdateAfter)
        {
            notices.Add(new(HostHealthRule.PendingUpdate, now - pendingSince, false));
            updateNoticed = true;
        }
        return notices;
    }
}
