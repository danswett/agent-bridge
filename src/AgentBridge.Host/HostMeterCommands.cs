using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// `agent-bridge-host meter [--profile <name>] [--window <seconds>]`: the running host's meter (HostMeter, host.meter) as one JSON line,
// for a person or a tool measuring by hand. With --window it reads the meter at the start and the end of the window and prints rates
// (B1, #7696): calls per hour by verb, timers created and fired per minute by owner, bytes allocated per second and collections per
// minute, so a slice's before and after are two runs of the same window beside quality's efficiency-baseline. Read-only; numbers,
// owner names and op names only.
public static class HostMeterCommands
{
    public const string Usage = "usage: agent-bridge-host meter [--profile <name>] [--window <seconds 1-86400>]";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<JsonElement>>? call, Func<TimeSpan, Task>? wait = null)
    {
        string? profile = null;
        int? window = null;
        if (args.Count == 0 || args[0] != "meter") { error.WriteLine(Usage); return 2; }
        for (var i = 1; i < args.Count; i += 2)
        {
            if (i + 1 >= args.Count) { error.WriteLine(Usage); return 2; }
            if (args[i] == "--profile" && profile is null) { profile = args[i + 1]; }
            else if (args[i] == "--window" && window is null && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 86400) { window = seconds; }
            else { error.WriteLine(Usage); return 2; }
        }
        profile ??= "default";
        if (!Identity.IsValidProfile(profile)) { error.WriteLine(Usage); return 2; }
        call ??= async where =>
        {
            await using var channel = await LocalClient.ConnectAsync(where);
            await channel.HelloAsync();
            return await channel.CallAsync(HostMeter.Op, new { });
        };
        wait ??= span => Task.Delay(span);
        var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
        async Task<HostMeterSnapshot> Read()
        {
            var snapshot = (await call(endpoint)).Deserialize<HostMeterSnapshot>(ProtocolJson.Options) ?? throw new JsonException("no meter");
            return snapshot.Schema == HostMeter.Schema ? snapshot : throw new JsonException("another meter schema");
        }
        try
        {
            var first = await Read();
            if (window is not { } span) { output.WriteLine(JsonSerializer.Serialize(first, ProtocolJson.Options)); return 0; }
            // An older host without elapsed measures no window: said at once, not after waiting the window out.
            const string Older = "meter unavailable: the host is too old to measure a window; update the host";
            if (first.Elapsed is not { } from) { error.WriteLine(Older); return 6; }
            await wait(TimeSpan.FromSeconds(span));
            var last = await Read();
            // Another host run in between has counts of its own from zero: a rate across the two would be wrong, so none is given.
            if (last.Since != first.Since) { error.WriteLine("meter unavailable: the host restarted during the window"); return 6; }
            if (last.Elapsed is not { } to) { error.WriteLine(Older); return 6; }
            // The window is the host's monotonic elapsed time; a wall clock set back or forward meanwhile (beyond 2s or 5%) makes the
            // from/to times wrong, so no rate is given, nor for a "to" not after "from" however small the gap.
            var seconds = to - from;
            if (seconds <= 0 || last.At <= first.At || Math.Abs((last.At - first.At).TotalSeconds - seconds) > Math.Max(2, seconds * 0.05))
            { error.WriteLine("meter unavailable: the host's clock moved during the window"); return 6; }
            output.WriteLine(JsonSerializer.Serialize(Rates(first, last), ProtocolJson.Options));
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
            or InvalidOperationException or UnauthorizedAccessException)
        { error.WriteLine($"meter unavailable: {e.GetType().Name}: {e.Message}"); return 6; }
    }

    // The calls the end read itself makes (RunAsync's call: one hello, one host.meter), counted before its snapshot is taken.
    static readonly string[] OwnRead = [Ops.Hello, HostMeter.Op];

    // Over the window the two snapshots measured (the host's monotonic clock), each count's growth only: a name first seen in the window
    // grew from 0. The end read's own calls are not the host's load, so they are taken off, from "other" where the name cap put them.
    // Both snapshots carry elapsed (RunAsync refuses a window without).
    internal static HostMeterRates Rates(HostMeterSnapshot first, HostMeterSnapshot last)
    {
        var seconds = last.Elapsed!.Value - first.Elapsed!.Value;
        var calls = first.Calls.ToDictionary(c => c.Verb, c => c.Count, StringComparer.Ordinal);
        foreach (var verb in OwnRead.Select(v => last.Calls.Any(c => c.Verb == v) ? v : HostMeter.Other))
        { calls[verb] = calls.GetValueOrDefault(verb) + 1; }
        var timers = first.Timers.ToDictionary(t => t.Owner, StringComparer.Ordinal);
        return new(HostMeter.Schema, first.At, last.At, Math.Round(seconds, 3),
            [.. last.Calls.Select(c => new HostMeterCallRate(c.Verb, Math.Round((c.Count - calls.GetValueOrDefault(c.Verb)) * 3600 / seconds, 2)))
                .Where(c => c.PerHour > 0).OrderByDescending(c => c.PerHour).ThenBy(c => c.Verb, StringComparer.Ordinal)],
            [.. last.Timers.Select(t => new HostMeterTimerRate(t.Owner,
                    Math.Round((t.Created - (timers.TryGetValue(t.Owner, out var was) ? was.Created : 0)) * 60 / seconds, 3),
                    Math.Round((t.Fired - (timers.TryGetValue(t.Owner, out var had) ? had.Fired : 0)) * 60 / seconds, 3)))
                .Where(t => t.CreatedPerMinute > 0 || t.FiredPerMinute > 0).OrderByDescending(t => t.FiredPerMinute).ThenBy(t => t.Owner, StringComparer.Ordinal)],
            Math.Round((last.AllocatedBytes - first.AllocatedBytes) / seconds, 1),
            [.. last.Collections.Zip(first.Collections, (b, a) => Math.Round((b - a) * 60 / seconds, 3))]);
    }
}

public sealed record HostMeterRates(int Schema, DateTimeOffset From, DateTimeOffset To, double WindowSeconds, HostMeterCallRate[] Calls,
    HostMeterTimerRate[] Timers, double AllocatedBytesPerSecond, double[] CollectionsPerMinute);
public sealed record HostMeterCallRate(string Verb, double PerHour);
public sealed record HostMeterTimerRate(string Owner, double CreatedPerMinute, double FiredPerMinute);
