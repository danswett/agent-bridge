using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// #7608 / VM6: a relay sign-in lasts 30 days and a host connected past its end is refused at its next reconnect, so the account line
// says to sign in again a week ahead, and plainly once it has ended.
public sealed class SettingsAccountWordsTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_account_line_warns_a_week_ahead_and_says_when_the_sign_in_has_ended()
    {
        Assert.Equal("Not signed in: this machine's sessions are only in this app", SettingsViewModel.AccountWords(null, Now));
        Assert.Equal("Signed in as dana", SettingsViewModel.AccountWords(new HostAccount("dana", "42"), Now));
        Assert.Equal("Signed in as dana", SettingsViewModel.AccountWords(new HostAccount("dana", "42", Now.AddDays(8)), Now));
        Assert.StartsWith("Signed in as dana until ", SettingsViewModel.AccountWords(new HostAccount("dana", "42", Now.AddDays(7)), Now));
        Assert.EndsWith("sign in again before then to stay connected", SettingsViewModel.AccountWords(new HostAccount("dana", "42", Now.AddHours(1)), Now));
        Assert.StartsWith("Signed in as dana, but that sign-in ended on ", SettingsViewModel.AccountWords(new HostAccount("dana", "42", Now), Now));
        Assert.EndsWith(": sign in again", SettingsViewModel.AccountWords(new HostAccount("dana", "42", Now.AddDays(-1)), Now));
    }
}
