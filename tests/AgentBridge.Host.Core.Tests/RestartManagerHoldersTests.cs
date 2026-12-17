using AgentBridge.Host.Core.Processes;
using Xunit;

public sealed class RestartManagerHoldersTests
{
    // Each read sees the next holder list, the way the real list moves while a scanner
    // or indexer opens and closes the file between the sizing read and the filling read.
    sealed class MovingList(params int[][] lists) : SystemProcessInspector.IRestartManager
    {
        int _reads;
        public int Reads => _reads;
        public bool Ended { get; private set; }
        public Func<int>? FailRegister { get; init; }
        public Func<int>? FailRead { get; init; }

        public int Start(out uint session) { session = 7; return 0; }

        public int Register(uint session, string path) => FailRegister?.Invoke() ?? 0;

        public int GetList(uint session, int capacity, out uint needed, out IReadOnlyList<int> pids)
        {
            var list = lists[Math.Min(_reads++, lists.Length - 1)];
            needed = (uint)list.Length;
            if (FailRead is not null) { pids = [999]; return FailRead(); }
            if (list.Length > capacity) { pids = []; return SystemProcessInspector.ErrorMoreData; }
            pids = list;
            return 0;
        }

        public void End(uint session) => Ended = true;
    }

    [Fact]
    public void A_holder_list_that_grows_between_reads_is_read_again_instead_of_reported_empty()
    {
        var rm = new MovingList([41], [41, 42], [41, 42]);

        var holders = SystemProcessInspector.RestartManagerHolders("codex.lock", rm);

        Assert.Equal([41, 42], holders);
        Assert.True(rm.Ended);
    }

    [Fact]
    public void A_file_with_more_than_sixty_four_holders_names_them_all()
    {
        var many = Enumerable.Range(1000, 65).ToArray();
        var rm = new MovingList(many);

        Assert.Equal(many, SystemProcessInspector.RestartManagerHolders("codex.lock", rm));
    }

    [Fact]
    public void A_holder_list_that_never_settles_gives_up_after_a_bounded_number_of_reads()
    {
        var growing = Enumerable.Range(1, 100).Select(n => Enumerable.Range(1, n).ToArray()).ToArray();
        var rm = new MovingList(growing);

        Assert.Empty(SystemProcessInspector.RestartManagerHolders("codex.lock", rm));
        Assert.Equal(8, rm.Reads);
        Assert.True(rm.Ended);
    }

    [Theory]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void The_holder_limit_accepts_its_boundary_and_rejects_larger_lists(int count, bool accepted)
    {
        var many = Enumerable.Range(1000, count).ToArray();
        var rm = new MovingList(many);

        var holders = SystemProcessInspector.RestartManagerHolders("codex.lock", rm);

        Assert.Equal(accepted ? many : [], holders);
        Assert.Equal(accepted ? 2 : 1, rm.Reads);
        Assert.True(rm.Ended);
    }

    [Fact]
    public void More_data_with_zero_needed_entries_stops_without_accepting_partial_results()
    {
        var rm = new MovingList(Array.Empty<int>()) { FailRead = () => SystemProcessInspector.ErrorMoreData };

        Assert.Empty(SystemProcessInspector.RestartManagerHolders("codex.lock", rm));
        Assert.Equal(1, rm.Reads);
        Assert.True(rm.Ended);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Registration_and_read_failures_always_end_the_started_session(bool register, bool throws)
    {
        var failure = new InvalidOperationException("native failure");
        Func<int> fail = () => throws ? throw failure : 5;
        var rm = new MovingList([41])
        {
            FailRegister = register ? fail : null,
            FailRead = register ? null : fail
        };

        if (throws)
        {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(
                () => SystemProcessInspector.RestartManagerHolders("codex.lock", rm)));
        }
        else
        {
            Assert.Empty(SystemProcessInspector.RestartManagerHolders("codex.lock", rm));
        }
        Assert.True(rm.Ended);
    }
}
