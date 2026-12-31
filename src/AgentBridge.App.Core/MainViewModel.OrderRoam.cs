namespace AgentBridge.App.Core;

// Your order roams (#759 W4): Settings' switch turns it on, what arrives is drawn once the list is quiet
// (Release, in MainViewModel.Order.cs), and App.xaml.cs hands it the relay link.
public sealed partial class MainViewModel
{
    OrderRoaming? roaming;

    // Where the keyring keeps the epoch key across restarts; set before Roaming is first read. Null keeps it in memory.
    public IKeyValueStore? RoamingKept { get; set; }

    public OrderRoaming Roaming
    {
        get
        {
            if (roaming is not null) { return roaming; }
            var made = roaming = new OrderRoaming(Order, Time, () => !Held, () => Rearrange(), then => AfterEvents(then), RoamingKept);
            if (Settings is { } s)
            {
                made.SetOptedIn(s.SyncOrderAccounts);
                s.PreferencesChanged += () => made.SetOptedIn(s.SyncOrderAccounts);
                s.FollowRoaming(made);
            }
            return made;
        }
    }
}
