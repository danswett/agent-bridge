using Microsoft.Data.Sqlite;

namespace AgentBridge.Inbox.Store;

public enum InputOwner { Legacy, Inbox }

// r-0 (§6, console-input-retirement.md): the shared sessions gate keyed by logical session id. Only inbox-owned sessions have a row, so a
// missing record (every pre-upgrade or legacy session) is legacy, never inbox. Bounded at MaxOwnedSessions rows, charged in BootstrapDb;
// written as control progress. INERT: nothing reads it for routing yet; activation (r-t) persists ownership here before publishing.
public sealed partial class InboxStore
{
    internal const int MaxOwnedSessions = 128;

    public InputOwner OwnerOf(string logicalSession) =>
        Rows("SELECT 1 FROM sessions WHERE session = $0", r => InputOwner.Inbox, logicalSession).SingleOrDefault();

    // #7788: whether a store file, opened read-only by path and never as a store (no key, write, checkpoint or migration), has this
    // session's row. Works for another account's store and for one Open refuses. A store from before the gate (user_version 1-4) owns
    // nothing; a schema this build does not know (a newer one may keep ownership elsewhere) or anything unreadable throws, and the caller
    // fails closed.
    public static bool HasSessionRow(string file, string logicalSession)
    {
        if (!File.Exists(file)) { throw new FileNotFoundException("no inbox store file", file); }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA query_only=1";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA user_version";
        var version = (long)command.ExecuteScalar()!;
        if (version is >= 1 and <= 4) { return false; }
        if (version is not (5 or 6 or 7)) { throw new InvalidDataException($"Inbox store schema {version} is not supported."); }
        command.CommandText = "SELECT 1 FROM sessions WHERE session = $s LIMIT 1";
        command.Parameters.AddWithValue("$s", logicalSession);
        return command.ExecuteScalar() is not null;
    }

    // Compare-and-set from the owner the caller read: legacy to inbox adds the row, inbox to legacy (a migration back, or the end) removes it.
    public string? SetOwner(string logicalSession, InputOwner expected, InputOwner next)
    {
        if (string.IsNullOrEmpty(logicalSession) || !Fits(logicalSession, MaxNameBytes)) { return "field-too-long"; }
        if (!Enum.IsDefined(expected) || !Enum.IsDefined(next)) { return "invalid-owner"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (OwnerOf(logicalSession) != expected) { return "stale-owner"; }
            if (expected == next) { return (string?)null; }
            if (next == InputOwner.Inbox)
            {
                if (Scalar<long>("SELECT count(*) FROM sessions") >= MaxOwnedSessions) { return "backpressure: sessions"; }
                Exec("INSERT INTO sessions VALUES($0, $1)", logicalSession, clock().UtcTicks);
            }
            else
            {
                // #8288 row 1 (N1c): a session that leaves the inbox takes its keeper schedules with it; none is re-armed for it again.
                Exec("DELETE FROM sessions WHERE session = $0", logicalSession);
                Exec("DELETE FROM keeper_schedules WHERE session = $0", logicalSession);
                Exec("DELETE FROM meta WHERE name = $0", ReloadName(logicalSession));
            }
            Commit();
            return (string?)null;
        });
    }
}
