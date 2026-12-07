using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AgentBridge.QualityBootstrap;

namespace AgentBridge.Quality.Tests;

public class QualityBootstrapNativeTests
{
    [Theory]
    [InlineData(0, 0, 0x10, true, true)]
    [InlineData(1, 0, 0x10, false, true)]
    [InlineData(0, 1, 0x10, true, false)]
    [InlineData(0, 0, 0, true, false)]
    public void Native_provider_layout_preserves_signer_and_timestamp_errors(int signerError, int timestampError, int counterType, bool valid, bool timestamp)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) return;
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=bootstrap-fake", key, HashAlgorithmName.SHA256);
        var oids = new OidCollection { new Oid(Bootstrap.CodeSigning) };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        var memory = Marshal.AllocHGlobal(144);
        try
        {
            Marshal.Copy(new byte[144], 0, memory, 144);
            // wintrust.h x64: dwError is at 40, csCounterSigners at 44, pasCounterSigners at 48.
            Marshal.WriteInt32(memory, 12, 1);
            Marshal.WriteIntPtr(memory, 16, memory + 128);
            Marshal.WriteInt32(memory, 40, signerError);
            Marshal.WriteInt32(memory, 44, 1);
            Marshal.WriteIntPtr(memory, 48, memory + 64);
            Marshal.WriteInt32(memory, 88, counterType);
            Marshal.WriteInt32(memory, 104, timestampError);
            Marshal.WriteIntPtr(memory, 136, certificate.Handle);
            var evidence = NativeSource.ReadEvidence(memory, "signed-version");
            Assert.Equal(valid, evidence.Valid);
            Assert.Equal(timestamp, evidence.Timestamp);
            Assert.Contains(Bootstrap.CodeSigning, evidence.Ekus);
            Assert.Equal("signed-version", evidence.Version);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }
}
