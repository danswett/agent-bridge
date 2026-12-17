using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.App.Core;

public sealed record UpdateDownloadTarget(string Release, string Source, PackageDigest? Digest,
    DateTimeOffset At, int Attempts, string? Failure = null, bool Complete = false)
{
    // A feed override may contain private endpoint details; only its identity belongs in preferences.
    internal static string SourceKey(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    internal bool SameDigest(PackageDigest? digest) => Digest is null ? digest is null : digest is not null
        && string.Equals(Digest.Algorithm, digest.Algorithm, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Digest.Hex, digest.Hex, StringComparison.OrdinalIgnoreCase);
}

public sealed class UpdatePackageTlsException(string phase, Exception cause)
    : IOException($"TLS failed while {phase} the update package ({Provenance(cause)})", cause)
{
    internal static bool IsTls(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }) { return true; }
        }
        return false;
    }

    // Types and HRESULTs retain the failing chain without persisting certificate, URL or exception text.
    internal static string Provenance(Exception error)
    {
        List<string> chain = [];
        for (Exception? e = error; e is not null; e = e.InnerException) { chain.Add($"{e.GetType().Name}:0x{e.HResult:X8}"); }
        return string.Join(" -> ", chain);
    }
}
