using AgentBridge.Host;
using Xunit;

public sealed class SecretInputTests
{
    [Fact]
    public void Typed_and_pasted_characters_echo_only_masks_and_backspace_removes_a_mask()
    {
        const string secret = "fixture-not-a-password";
        var keys = new Queue<ConsoleKeyInfo>(("x" + secret).Select(c => new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false)));
        keys.Enqueue(new('\0', ConsoleKey.Backspace, false, false, false));
        keys.Enqueue(new('\r', ConsoleKey.Enter, false, false, false));
        var output = new StringWriter();
        Assert.Equal(("x" + secret)[..^1], SecretInput.Read(output, () => keys.Dequeue()));
        Assert.Contains(new string('*', secret.Length + 1) + "\b \b", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("fixture", output.ToString(), StringComparison.Ordinal);
    }
}
