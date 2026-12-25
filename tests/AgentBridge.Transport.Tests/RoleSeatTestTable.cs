using Azure;
using Azure.Data.Tables;
using AgentBridge.Relay;

namespace AgentBridge.Transport.Tests;

// Table service semantics for one partition: ETags, If-Match, Add conflicts, atomic transactions, the store's time.
internal sealed class RoleSeatTestTable : ISessionLogTable
{
    public readonly Dictionary<(string Partition, string Row), TableEntity> Rows = new();
    public DateTimeOffset Now = new(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
    public Func<Task>? BeforeSubmit;
    // Runs before each prefix query: a writer committing between a read's fence capture and its rows (pages, in Azure).
    public Func<Task>? BeforeQuery;
    // Runs before each prefix query with its prefix, so a test can hold one kind of read (the launch index's) in flight.
    public Func<string, Task>? BeforePrefixQuery;
    public bool Lost;
    public int Submits;
    int version;

    public Task<(TableEntity? Row, DateTimeOffset Now)> GetAsync(string partition, string row, CancellationToken ct) =>
        Task.FromResult((Rows.TryGetValue((partition, row), out var e) ? Copy(e) : null, Now));

    public async Task<IReadOnlyList<TableEntity>> QueryAsync(string partition, string prefix, CancellationToken ct)
    {
        if (BeforeQuery is { } racing) { await racing(); }
        if (BeforePrefixQuery is { } held) { await held(prefix); }
        return [.. Rows.Where(r => r.Key.Partition == partition && r.Key.Row.StartsWith(prefix, StringComparison.Ordinal)).Select(r => Copy(r.Value))];
    }

    public async Task SubmitAsync(IReadOnlyList<TableTransactionAction> actions, CancellationToken ct)
    {
        Submits++;
        if (BeforeSubmit is { } hook) { BeforeSubmit = null; await hook(); }
        var next = new Dictionary<(string, string), TableEntity>(Rows);
        foreach (var action in actions)
        {
            var row = (TableEntity)action.Entity;
            var found = next.TryGetValue((row.PartitionKey, row.RowKey), out var current);
            if (action.ActionType == TableTransactionActionType.Add && found) { throw new RequestFailedException(409, "EntityAlreadyExists"); }
            if (action.ActionType != TableTransactionActionType.Add && (!found || action.ETag != ETag.All && action.ETag != current!.ETag))
            { throw new RequestFailedException(found ? 412 : 404, "UpdateConditionNotSatisfied"); }
            if (action.ActionType == TableTransactionActionType.Delete) { next.Remove((row.PartitionKey, row.RowKey)); continue; }
            next[(row.PartitionKey, row.RowKey)] = new TableEntity(row) { ETag = new ETag($"W/\"{++version}\"") };
        }
        Rows.Clear();
        foreach (var p in next) { Rows[p.Key] = p.Value; }
        if (Lost) { throw new TimeoutException(); }
    }

    static TableEntity Copy(TableEntity e) => new(e) { ETag = e.ETag };
}
