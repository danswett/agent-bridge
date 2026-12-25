using System.Diagnostics;
using AgentBridge.Inbox.Keeper;
using Xunit;

// L2 (inbox-contract §6): the headless Copilot child's permissions are exactly the launch form's choice.
public sealed class AcpPermissionsTests
{
    static ProcessStartInfo Info()
    {
        var info = new ProcessStartInfo("copilot");
        info.ArgumentList.Add("--acp");
        info.Environment[AcpPermissions.AllowAllVariable] = "true";
        info.Environment[AcpPermissions.AssistedApprovalVariable] = "true";
        return info;
    }

    [Fact]
    public void Allow_all_adds_the_whole_grant_and_ask_adds_none_and_neither_inherits_the_allow_all_variable()
    {
        var all = AcpPermissions.Apply(Info(), "allowAll");
        Assert.Equal(["--acp", "--allow-all"], all.ArgumentList);
        Assert.False(all.Environment.ContainsKey(AcpPermissions.AllowAllVariable));
        var ask = AcpPermissions.Apply(Info(), "ask");
        Assert.Equal(["--acp"], ask.ArgumentList);
        Assert.False(ask.Environment.ContainsKey(AcpPermissions.AllowAllVariable) || ask.Environment.ContainsKey(AcpPermissions.AssistedApprovalVariable));
    }

    [Theory]
    [InlineData("Allow all")]
    [InlineData("allow-all")]
    [InlineData("")]
    public void An_unknown_choice_is_refused(string permissions) =>
        Assert.Throws<ArgumentException>(() => AcpPermissions.Apply(Info(), permissions));

    [Fact]
    public void A_raw_argument_string_is_refused_since_it_cannot_be_checked()
    {
        var info = new ProcessStartInfo("copilot", "--acp --allow-all");
        Assert.Throws<ArgumentException>(() => AcpPermissions.Apply(info, "ask"));
    }

    [Theory]
    [InlineData("--allow-all")]
    [InlineData("--allow-all-tools")]
    [InlineData("--allow-tool=shell")]
    [InlineData("--yolo")]
    [InlineData("--allow-url")]
    [InlineData("--allow-url=https://example.com")]
    [InlineData("--allow-all-paths")]
    [InlineData("--assisted-approval")]
    [InlineData("--add-dir")]
    [InlineData("--add-dir=C:\\elsewhere")]
    public void A_start_that_already_carries_an_allow_flag_is_refused_so_ask_cannot_be_overridden(string flag)
    {
        var info = Info();
        info.ArgumentList.Add(flag);
        Assert.Throws<ArgumentException>(() => AcpPermissions.Apply(info, "ask"));
    }
}