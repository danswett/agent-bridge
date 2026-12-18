using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SlotActivationTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("slot-activation-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 13, 16, 0, 0, TimeSpan.Zero));
    string FilePath => Path.Combine(root, SlotActivation.FileName);
    static string? Person() => null;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Absent_is_off() => Assert.False(SlotActivation.IsOn(root));

    [Fact]
    public void A_person_turns_it_on_and_off()
    {
        Assert.Null(SlotActivation.Set(root, true, Person, time));
        Assert.True(SlotActivation.IsOn(root));

        Assert.Null(SlotActivation.Set(root, false, Person, time));
        Assert.False(SlotActivation.IsOn(root));
        Assert.Empty(Directory.GetFiles(root, ".slot-activation-*"));
    }

    [Fact]
    public void An_agent_is_refused_and_nothing_changes()
    {
        Assert.Equal("agent session", SlotActivation.Set(root, true, () => "agent session", time));
        Assert.False(File.Exists(FilePath));

        Assert.Null(SlotActivation.Set(root, true, Person, time));
        Assert.Equal("agent session", SlotActivation.Set(root, false, () => "agent session", time));
        Assert.True(SlotActivation.IsOn(root));
    }

    // The real guard, with this test's session named: a session the host launched is refused.
    [Fact]
    public void The_default_guard_is_the_host_lifecycle_refusal()
    {
        Assert.NotNull(SlotActivation.Set(root, true, () => LifecycleGuard.Refusal("slot-activation-test"), time));
        Assert.False(SlotActivation.IsOn(root));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"On":true}""")]
    [InlineData("""{"On":true,"ChangedAt":"2026-12-13T16:00:00+00:00","Extra":1}""")]
    [InlineData("""{"On":true,"ChangedAt":"2026-12-13T16:00:00+01:00"}""")]
    [InlineData("""{"On":"yes","ChangedAt":"2026-12-13T16:00:00+00:00"}""")]
    [InlineData("on")]
    [InlineData("""{"On":false,"On":true,"ChangedAt":"2026-12-13T16:00:00+00:00"}""")]
    public void Anything_damaged_reads_as_off(string content)
    {
        File.WriteAllText(FilePath, content);
        Assert.False(SlotActivation.IsOn(root));
    }

    [Fact]
    public void An_unreadable_setting_reads_as_off()
    {
        Directory.CreateDirectory(FilePath);
        Assert.False(SlotActivation.IsOn(root));
    }

    [Fact]
    public void An_oversized_file_reads_as_off()
    {
        Assert.Null(SlotActivation.Set(root, true, Person, time));
        File.AppendAllText(FilePath, new string(' ', 1024));
        Assert.False(SlotActivation.IsOn(root));
    }

    [Fact]
    public void The_written_record_is_exactly_the_state_and_when()
    {
        Assert.Null(SlotActivation.Set(root, true, Person, time));
        var node = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        Assert.Equal(["On", "ChangedAt"], node.Select(p => p.Key));
        Assert.Equal(time.GetUtcNow(), node["ChangedAt"]!.GetValue<DateTimeOffset>());
    }
}
