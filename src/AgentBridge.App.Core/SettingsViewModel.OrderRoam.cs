namespace AgentBridge.App.Core;

// Settings' line under 'Sync session order' (#759 W5): what the order roaming is doing now.
public sealed partial class SettingsViewModel
{
    OrderRoaming? roaming;

    public string OrderRoamStatus => roaming is { } r
        ? OrderRoamText(r.Enabled, r.Linked, r.State, r.SyncedAt, clock.GetUtcNow())
        : OrderRoamText(SyncOrder, false, OrderRoamState.Off, null, clock.GetUtcNow());

    public void FollowRoaming(OrderRoaming r)
    {
        if (roaming is { } was) { was.Changed -= RoamChanged; }
        roaming = r;
        r.Changed += RoamChanged;
        RoamChanged();
    }

    void RoamChanged()
    {
        Raise(nameof(OrderRoamStatus));
        Raise(nameof(SyncOrder));
        Raise(nameof(CanSyncOrder));
    }

    public static string OrderRoamText(bool enabled, bool linked, OrderRoamState state, DateTimeOffset? syncedAt, DateTimeOffset now)
    {
        if (!enabled) { return "Off"; }
        if (state == OrderRoamState.Unavailable) { return "Unavailable: the account keys could not be read"; }
        if (!linked) { return "Waiting for the relay"; }
        return state switch
        {
            OrderRoamState.Waiting => "Waiting for another of your devices",
            OrderRoamState.NotFullySynced => "Not fully synced",
            OrderRoamState.Synced when syncedAt is { } at => $"Synced {Ago(now - at)}",
            _ => "Syncing…",
        };
    }

    static string Ago(TimeSpan span) => span switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } => $"{(int)span.TotalMinutes} min ago",
        { TotalDays: < 1 } => $"{(int)span.TotalHours} h ago",
        _ => $"{(int)span.TotalDays} d ago",
    };
}
