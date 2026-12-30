using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Inbox.Keeper;

// #9148 (inbox-contract §6): the host asks its keeper to end only if its session is between turns (Event, no data), and the keeper answers
// (Op) after deciding under the gate that sends prompts: "ending", after which no prompt goes and the runtime is ended as keeper.end ends it,
// or "turn-open", naming the open turn when there is one, after which nothing changes. A keeper that can be asked says so in every
// keeper.turn report (ends: Ends); the host asks no other.
public static class KeeperEndIfBetween
{
    public const string Event = "keeper.end-if-between", Op = "keeper.end-result", Ends = "if-between";
    public const string Ending = "ending", TurnOpen = "turn-open";

    // The op's data. turn is left out when no turn is named (ending, or a turn about to start).
    public static JsonObject Payload(Guid request, bool ending, string? turn)
    {
        var data = new JsonObject { ["request"] = request.ToString("D"), ["result"] = ending ? Ending : TurnOpen };
        if (!ending && turn is not null) { data["turn"] = turn; }
        return data;
    }

    // #10639: a stuck-turn recovery asks with data {turn, since}, the turn it judged stuck: then the keeper ends only while that same turn (by
    // id and start, its own or one the runtime started) is the one open, and answers turn-open otherwise. Without it, between turns only.
    public static JsonObject Judging(string turn, DateTimeOffset since) => new() { ["turn"] = turn, ["since"] = since.ToString("O", CultureInfo.InvariantCulture) };
    public static (string Turn, DateTimeOffset Since)? Judged(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("turn", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 and <= 64 } turn
        && data.TryGetProperty("since", out var s) && s.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParseExact(s.GetString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since) ? (turn, since) : null;
    // The keeper's link carries event names only, so a judged turn rides after the name, on the next line.
    public static string Heard(string name, JsonElement data) => name == Event && Judged(data) is not null ? $"{Event}\n{data.GetRawText()}" : name;
    public static bool Asks(string heard) => heard == Event || heard.StartsWith(Event + "\n", StringComparison.Ordinal);
    public static (string Turn, DateTimeOffset Since)? Judged(string heard)
    {
        if (!heard.StartsWith(Event + "\n", StringComparison.Ordinal)) { return null; }
        using var data = JsonDocument.Parse(heard[(Event.Length + 1)..]);
        return Judged(data.RootElement);
    }

    // The keeper's side: decide, then answer within AnswerWithin. The decision stands whatever happens to the answer: once closed, no prompt
    // goes, so the runtime is ended even if the host never hears "ending" (it reads no answer as turn-open, then sees the keeper exit).
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);
    public static async Task<bool> AnswerAsync(Guid request, Func<(bool Ending, string? Turn)> decide,
        Func<JsonObject, CancellationToken, Task<string?>> send, Action<string> log, CancellationToken ct)
    {
        var (ending, turn) = decide();
        log($"keeper: end-if-between: {(ending ? Ending : TurnOpen)} ({turn ?? "-"})");
        string? refused;
        try { refused = await send(Payload(request, ending, turn), ct).WaitAsync(AnswerWithin, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { refused = e.GetType().Name; }
        if (refused is not null) { log($"keeper: the end-if-between answer was not taken ({refused})"); }
        return ending;
    }
}
