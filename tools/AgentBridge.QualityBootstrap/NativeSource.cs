using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AgentBridge.QualityBootstrap;

public sealed class NativeSource : IBootstrapSource
{
    static Process Start(string path)
    {
        try
        {
            var gh = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified).Select(p => Path.Combine(p, "gh.exe"))
                .FirstOrDefault(File.Exists) ?? throw new BootstrapRefusal("transport");
            return Process.Start(new ProcessStartInfo(gh, ["api", path])
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })
                ?? throw new BootstrapRefusal("transport");
        }
        catch (Win32Exception) { throw new BootstrapRefusal("transport"); }
    }
    static void ReadGh(string path, Stream destination)
    {
        using var process = Start(path);
        var error = process.StandardError.ReadToEndAsync();
        var buffer = new byte[81920];
        long total = 0;
        try
        {
            int count;
            while ((count = process.StandardOutput.BaseStream.Read(buffer)) > 0)
            {
                total += count;
                if (total > 256L * 1024 * 1024) throw new BootstrapRefusal("size");
                destination.Write(buffer, 0, count);
            }
            process.WaitForExit();
            _ = error.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new BootstrapRefusal("transport");
        }
        catch (IOException) { throw new BootstrapRefusal("transport"); }
        finally { if (!process.HasExited) process.Kill(); }
    }
    public JsonDocument Read(string path)
    {
        using var bytes = new MemoryStream();
        ReadGh(path, bytes);
        return JsonDocument.Parse(bytes.ToArray());
    }
    public void Download(string path, string destination)
    {
        using var file = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        ReadGh(path, file);
    }
    public SignatureEvidence Inspect(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, pointer, false);
        var data = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(),
            Ui = 2,
            Revocation = 1,
            Choice = 1,
            File = pointer,
            Action = 1,
            Flags = 0x80
        };
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        try
        {
            if (WinVerifyTrust(IntPtr.Zero, ref action, ref data) != 0)
                return new(false, false, [], null);
            var signerPointer = WTHelperGetProvSignerFromChain(WTHelperProvDataFromStateData(data.State), 0, false, 0);
            return ReadEvidence(signerPointer, FileVersionInfo.GetVersionInfo(path).ProductVersion);
        }
        finally
        {
            data.Action = 2;
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            Marshal.DestroyStructure<TrustFile>(pointer);
            Marshal.FreeHGlobal(pointer);
        }
    }
    internal static SignatureEvidence ReadEvidence(IntPtr signerPointer, string? version)
    {
        if (signerPointer == IntPtr.Zero) return new(false, false, [], null);
        var signer = Marshal.PtrToStructure<ProviderSigner>(signerPointer);
        if (signer.CertificateCount == 0 || signer.Certificates == IntPtr.Zero) return new(false, false, [], null);
        var certificate = Marshal.PtrToStructure<ProviderCertificate>(signer.Certificates);
        using var cert = new X509Certificate2(certificate.Certificate);
        var ekus = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(e => e.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>())
            .Select(o => o.Value!).ToArray();
        var counter = signer.CounterSignerCount > 0 && signer.CounterSigners != IntPtr.Zero
            ? Marshal.PtrToStructure<ProviderSigner>(signer.CounterSigners) : default;
        var timestamp = counter.Type == 0x10 && counter.Error == 0;
        return new(signer.Error == 0, timestamp, ekus, version);
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TrustFile { public uint Size; public string Path; public IntPtr Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public uint Size; public IntPtr Policy, Sip; public uint Ui, Revocation, Choice;
        public IntPtr File; public uint Action; public IntPtr State, Url; public uint Flags, Context; public IntPtr Settings;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProviderSigner
    {
        public uint Size; public System.Runtime.InteropServices.ComTypes.FILETIME Time;
        public uint CertificateCount; public IntPtr Certificates; public uint Type; public IntPtr Signer;
        public uint Error, CounterSignerCount; public IntPtr CounterSigners, Chain;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProviderCertificate { public uint Size; public IntPtr Certificate; }
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr data, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counter, uint index);
}
