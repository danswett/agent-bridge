using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Inbox.Keeper;
using Xunit;

// #8678 review (fail closed): the keeper holds the session it runs against resumable retention, and a resume it cannot hold is not loaded.
public sealed class KeeperSessionHoldTests : IDisposable
{
    readonly string home = Directory.CreateTempSubdirectory("keeper-hold-").FullName;
    readonly string id = Guid.NewGuid().ToString("D");

    public void Dispose() { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }

    [Fact]
    public async Task The_session_is_held_until_the_keeper_ends_and_a_second_take_is_a_no_op()
    {
        var keep = new KeeperSessionHold(home);
        Assert.Null(await keep.TakeAsync(id, default));
        Assert.Null(await keep.TakeAsync(id, default));
        Assert.Null(ResumableHold.Alone(home, id));
        keep.Dispose();
        using var moved = ResumableHold.Alone(home, id);
        Assert.NotNull(moved);
    }

    [Fact]
    public async Task A_resume_the_keeper_cannot_hold_is_not_loaded_with_its_line_and_exit_9()
    {
        using var moving = ResumableHold.Alone(home, id);
        using var keep = new KeeperSessionHold(home, TimeSpan.FromMilliseconds(100));
        var lines = new List<string>();

        Assert.Equal(KeeperServe.ResumeFailed, await KeeperCommand.HoldResumeAsync(keep, id, lines.Add, default));
        Assert.Equal($"{KeeperServe.ResumeFailedCode} keeper: session {id} was not loaded: {KeeperCommand.Plain(LaunchService.HoldRefused(id))}", Assert.Single(lines));
        Assert.Equal(LaunchService.HoldRefused(id), await keep.TakeAsync(id, default));
        Assert.Null(await KeeperCommand.HoldResumeAsync(new KeeperSessionHold(home), null, lines.Add, default));
    }

    // #9593 review: a new session the keeper cannot hold is refused its naming with why, said in the host log as a resume's is.
    [Fact]
    public async Task A_new_session_the_keeper_cannot_hold_is_refused_and_says_why()
    {
        using var moving = ResumableHold.Alone(home, id);
        using var keep = new KeeperSessionHold(home, TimeSpan.FromMilliseconds(100));
        var lines = new List<string>();

        Assert.Equal(LaunchService.HoldRefused(id), await KeeperCommand.HoldNamedAsync(keep, id, lines.Add, default));
        Assert.Equal($"keeper: session {id} was not held: {KeeperCommand.Plain(LaunchService.HoldRefused(id))}", Assert.Single(lines));
    }
}
