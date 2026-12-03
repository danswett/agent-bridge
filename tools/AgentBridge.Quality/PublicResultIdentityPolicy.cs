using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal readonly record struct PublicResultIdentityContext(
    string? ComputerName,
    string? MachineName,
    string? RunnerName,
    string? UserNameEnvironment,
    string? UserEnvironment,
    string? UserName);

internal static class PublicResultIdentityPolicy
{
    const string Identifier = @"[\p{L}_][\p{L}\p{M}\p{Nd}_]*(?:`[0-9]+)?";
    const RegexOptions PrivateOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static bool IsClassName(string? value, PublicResultIdentityContext identity) =>
        IsAllowed(value, $@"{Identifier}(?:[.+]{Identifier})*", identity);

    public static bool IsMethodName(string? value, PublicResultIdentityContext identity) =>
        IsAllowed(value, Identifier, identity);

    // The caller supplies the basename; paths are not normalized or stripped here.
    public static bool IsAssemblyName(string? value, PublicResultIdentityContext identity) =>
        IsAllowed(value, @"[\p{L}\p{Nd}_.-]+\.dll", identity);

    static bool IsAllowed(string? value, string pattern, PublicResultIdentityContext identity)
    {
        if (value is null || value.Length > 600 || !Regex.IsMatch(value, $@"\A(?:{pattern})\z"))
            return false;
        if (Regex.IsMatch(value, @"(?<![\p{L}\p{Nd}])vm[0-9]+(?![\p{L}\p{Nd}])", PrivateOptions))
            return false;
        string?[] sources = [identity.ComputerName, identity.MachineName, identity.RunnerName,
            identity.UserNameEnvironment, identity.UserEnvironment, identity.UserName];
        foreach (var source in sources)
        {
            if (string.IsNullOrEmpty(source) || IsOrdinaryAccount(source)) continue;
            if (Regex.IsMatch(value, $@"(?<![\p{{L}}\p{{Nd}}]){Regex.Escape(source)}(?![\p{{L}}\p{{Nd}}])", PrivateOptions))
                return false;
        }
        return true;
    }

    static bool IsOrdinaryAccount(string source) =>
        source.Equals("runner", StringComparison.OrdinalIgnoreCase) ||
        source.Equals("runneradmin", StringComparison.OrdinalIgnoreCase) ||
        source.Equals("root", StringComparison.OrdinalIgnoreCase) ||
        source.Equals("system", StringComparison.OrdinalIgnoreCase);
}
