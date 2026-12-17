using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.QualityBootstrap;

public sealed class BootstrapRefusal(string cause) : Exception("Quality bootstrap: cause=" + cause)
{
    public string Cause { get; } = cause;
}
public sealed record SignatureEvidence(bool Valid, bool Timestamp, string[] Ekus, string? Version);
public interface IBootstrapSource
{
    JsonDocument Read(string path);
    void Download(string path, string destination);
    SignatureEvidence Inspect(string path);
}
public static class Bootstrap
{
    public const string PublicTrust = "1.3.6.1.4.1.311.97.1.0";
    public const string CodeSigning = "1.3.6.1.5.5.7.3.3";
    public static string Get(IBootstrapSource source, string repository, string commit, string pin, string temp)
    {
        if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z") ||
            repository.Split('/').Any(p => p is "." or "..") ||
            !Regex.IsMatch(commit, @"\A[0-9a-f]{40}\z") ||
            !Path.IsPathFullyQualified(temp) || temp.IndexOfAny(['\r', '\n']) >= 0)
            throw new BootstrapRefusal("input");
        var directory = Path.Combine(temp, "quality-" + Guid.NewGuid());
        var accepted = false;
        Directory.CreateDirectory(directory);
        try
        {
            if (!Regex.IsMatch(pin, @"\A1\.3\.6\.1\.4\.1\.311\.97(\.[0-9]+){4}\z"))
                throw new BootstrapRefusal("publisher");
            var name = "quality-win-x64-" + commit;
            using var artifacts = source.Read($"repos/{repository}/actions/artifacts?name={name}&per_page=100");
            var matches = artifacts.RootElement.GetProperty("artifacts").EnumerateArray()
                .Where(a => !a.GetProperty("expired").GetBoolean() && a.GetProperty("name").GetString() == name &&
                    a.GetProperty("workflow_run").GetProperty("head_sha").GetString() == commit &&
                    a.GetProperty("workflow_run").GetProperty("head_branch").GetString() == "main")
                .OrderByDescending(a => a.GetProperty("id").GetInt64()).ToArray();
            if (matches.Length == 0) throw new BootstrapRefusal("missing");
            var artifact = matches[0];
            using var run = source.Read($"repos/{repository}/actions/runs/{artifact.GetProperty("workflow_run").GetProperty("id").GetInt64()}");
            if (run.RootElement.GetProperty("path").GetString() != ".github/workflows/quality-tool.yml" ||
                run.RootElement.GetProperty("event").GetString() != "push" ||
                run.RootElement.GetProperty("head_sha").GetString() != commit)
                throw new BootstrapRefusal("provenance");
            var archivePath = Path.Combine(directory, "tool.zip");
            source.Download($"repos/{repository}/actions/artifacts/{artifact.GetProperty("id").GetInt64()}/zip", archivePath);
            var payload = Path.Combine(directory, "payload");
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                if (archive.Entries.Count != 2 ||
                    !archive.Entries.Select(e => e.FullName).Order().SequenceEqual(new[] { "SHA256", "agent-bridge-quality.exe" }.Order()) ||
                    archive.Entries.Any(e => e.Length <= 0 || e.Length > 256L * 1024 * 1024) ||
                    archive.GetEntry("SHA256")!.Length > 128)
                    throw new BootstrapRefusal("contents");
                archive.ExtractToDirectory(payload);
            }
            var exe = Path.Combine(payload, "agent-bridge-quality.exe");
            // Hold the verified bytes against writes/replacement while native signature/version readers open them.
            using var image = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            var digest = File.ReadAllText(Path.Combine(payload, "SHA256")).Trim();
            if (!Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z") ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(image)), digest, StringComparison.OrdinalIgnoreCase))
                throw new BootstrapRefusal("hash");
            SignatureEvidence signature;
            try { signature = source.Inspect(exe); }
            catch (CryptographicException) { throw new BootstrapRefusal("signature"); }
            if (!signature.Valid) throw new BootstrapRefusal("signature");
            if (!signature.Ekus.Contains(pin) || !signature.Ekus.Contains(PublicTrust) || !signature.Ekus.Contains(CodeSigning))
                throw new BootstrapRefusal("publisher");
            if (!signature.Timestamp) throw new BootstrapRefusal("timestamp");
            if (signature.Version != "0.1.0+" + commit) throw new BootstrapRefusal("commit");
            File.Delete(archivePath);
            accepted = true;
            return payload;
        }
        catch (InvalidDataException) { throw new BootstrapRefusal("contents"); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw new BootstrapRefusal("metadata"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new BootstrapRefusal("io"); }
        finally { if (!accepted) Directory.Delete(directory, recursive: true); }
    }
}
