using System.Diagnostics;
using System.Security.Cryptography;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// The shipped and the installed script-run launcher as the app reads them, without elevation (design/script-credentials-run.md section 4). This is for what the person is
// shown and for the version rules only; it is no barrier, and the elevated step must check the file it installs itself.
public sealed class DiskLauncherFiles : ILauncherFiles
{
    readonly string offered;
    readonly string installed;

    public DiskLauncherFiles(string offeredPath, string installedPath)
    {
        if (!Path.IsPathFullyQualified(offeredPath) || !Path.IsPathFullyQualified(installedPath)) { throw new ArgumentException("a launcher is named by its full path"); }
        (offered, installed) = (offeredPath, installedPath);
    }

    public LauncherFile? Offered() => Read(offered);
    public LauncherFile? Installed() => Read(installed);

    // Null only when there is certainly no file. One that is there but cannot be read has no version and no hash, which the rules refuse.
    static LauncherFile? Read(string path)
    {
        try
        {
            // Held open with writers denied, so the version and the hash are of the same bytes.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexStringLower(SHA256.HashData(file));
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.FileVersion is null ? null : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            return new(path, version, hash);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(path, null, null); }
    }
}
