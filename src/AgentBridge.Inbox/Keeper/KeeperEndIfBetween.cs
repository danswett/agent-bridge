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
    // #10759: the host's probe (Probe, with its own probe id, a UUID: {probe}), asked of every keeper an update stops before any is asked to end, so an update one turn
    // refuses ends no session. The keeper answers with the same op, Between or InTurn (naming the open turn when there is one), by the
    // same decision as the end, echoing the probe id, and closes nothing; the host takes an answer only to the probe it names (#10759 review:
    // a late answer to an earlier probe is dropped). A keeper that can be probed says so in every keeper.turn report (probe: true).
    public const string Probe = "keeper.between-turns", Between = "between", InTurn = "in-turn";

    // The op's data. turn is left out when no turn is named (ending, or a turn about to start).
    public static JsonObject Payload(Guid request, bool ending, string? turn, string? probe = null)
    {
        var data = new JsonObject { ["request"] = request.ToString("D"), ["result"] = Result(ending, probe is not null) };
        if (!ending && turn is not null) { data["turn"] = turn; }
        if (probe is not null) { data["probe"] = probe; }
        return data;
    }

    static string Result(bool ending, bool probe) => probe ? (ending ? Between : InTurn) : ending ? Ending : TurnOpen;

    // The keeper's side: decide, then answer within AnswerWithin. The decision stands whatever happens to the answer: once closed, no prompt
    // goes, so the runtime is ended even if the host never hears "ending" (it reads no answer as turn-open, then sees the keeper exit).
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);
    public static async Task<bool> AnswerAsync(Guid request, Func<(bool Ending, string? Turn)> decide,
        Func<JsonObject, CancellationToken, Task<string?>> send, Action<string> log, CancellationToken ct, string? probe = null)
    {
        var (ending, turn) = decide();
        var asked = probe is not null ? "between-turns" : "end-if-between";
        log($"keeper: {asked}: {Result(ending, probe is not null)} ({turn ?? "-"})");
        string? refused;
        try { refused = await send(Payload(request, ending, turn, probe), ct).WaitAsync(AnswerWithin, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { refused = e.GetType().Name; }
        if (refused is not null) { log($"keeper: the {asked} answer was not taken ({refused})"); }
        return ending;
    }
}
