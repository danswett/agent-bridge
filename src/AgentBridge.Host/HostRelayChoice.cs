namespace AgentBridge.Host;

// Which relay a serving host connects to, and how it treats a refused token (#7608; one VM's 4001 bad-token after the 14021 update).
internal static class HostRelayChoice
{
    // There is one relay (owner, Dec 15). A release host uses it whatever a relay.txt, --relay or AGENT_BRIDGE_RELAY says; a token
    // from anywhere else is then refused there and a person signs in again. Development and CI builds keep their override.
    public static readonly Uri Production = new("https://relay.slipgates.com");

    public static Uri? ForBuild(Uri? chosen, bool release) =>
        !release || chosen is not null && chosen.Scheme == Uri.UriSchemeHttps && chosen.IsDefaultPort
            && string.Equals(chosen.Host, Production.Host, StringComparison.OrdinalIgnoreCase) ? chosen : Production;

    // A token goes only to the relay that issued it. A sign-in during the run binds the two together; the account a host starts
    // with is bound here to the relay saved with it (relay.txt, written at sign-in), read once with it, so a later sign-in in
    // another process never pairs the old token with the new relay. Taken from --relay or AGENT_BRIDGE_RELAY first, as before, a
    // host started with either sent its token to a relay that never issued it and was refused as bad-token. Null with no account,
    // no saved relay (signed in before relay.txt was kept) or one that cannot be read: the configured relay then serves, as before.
    public static Uri? AccountRelay(bool hasAccount, Func<Uri?> saved)
    {
        if (!hasAccount) { return null; }
        try { return saved(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // After a refused token (4001) or proof (4002), the host still says so and waits for a sign-in, but tries the relay again now
    // and then: 2, 4, 8, 16 then every 30 minutes. A refusal can pass (a relay briefly not its own), and a host left waiting stayed
    // off its fleet until someone restarted it. A token the relay really refuses is refused again; nothing is bypassed.
    public static TimeSpan RefusedRetry(int refusals) => TimeSpan.FromMinutes(Math.Min(30, 2 << Math.Clamp(refusals, 0, 4)));

    // While connected, how often the token's end is looked at, and how close it must be to ask for renewal: inside the relay's
    // window (TokenRenewalOptions.Window, 10 days), so the relay's clock running a little behind this one still agrees.
    public static readonly TimeSpan RenewCheck = TimeSpan.FromHours(6);
    public static readonly TimeSpan RenewWithin = TimeSpan.FromDays(9);
}
