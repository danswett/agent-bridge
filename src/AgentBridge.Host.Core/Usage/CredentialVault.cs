using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Usage;

// Where named launch tokens are kept (docs/design/agent-accounts.md): read at launch, written and removed only by a person
// at the machine (`agent-bridge-host accounts`). Windows' Credential Manager in the product; a fake in tests.
public interface ICredentialVault : ICredentialStore
{
    // Whether a credential is saved under the target, without decoding its value.
    bool Exists(string target);

    // Saves the value, replacing any; throws on failure, with no value in the message.
    void Write(string target, string value);

    // False when there was none.
    bool Delete(string target);
}

// Generic credentials of the current user, persisted on this machine only (never roaming, Eng ruling Q1), the value as UTF-16
// as Windows' own tools write it.
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialVault : ICredentialVault
{
    const uint Generic = 1;
    const uint LocalMachine = 2;
    const int NotFound = 1168;
    // CRED_MAX_CREDENTIAL_BLOB_SIZE.
    public const int MaxBytes = 5 * 512;

    readonly WindowsCredentialStore reader = new();

    public string? Read(string target) => reader.Read(target);

    public bool Exists(string target)
    {
        if (!CredReadW(target, Generic, 0, out var handle)) { return Marshal.GetLastWin32Error() is var code && code == NotFound ? false : throw new Win32Exception(code); }
        CredFree(handle);
        return true;
    }

    public void Write(string target, string value)
    {
        var blob = Encoding.Unicode.GetBytes(value);
        if (blob.Length > MaxBytes) { Array.Clear(blob); throw new ArgumentException($"the value is longer than Credential Manager keeps ({MaxBytes / 2} characters)"); }
        var buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(Math.Max(blob.Length, 1));
            Marshal.Copy(blob, 0, buffer, blob.Length);
            var credential = new WriteCredential
            {
                Type = Generic, TargetName = target, Comment = $"{Product.Name} launch token", UserName = "agent-bridge",
                CredentialBlobSize = (uint)blob.Length, CredentialBlob = buffer, Persist = LocalMachine,
            };
            if (!CredWriteW(ref credential, 0)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        }
        finally
        {
            // The blob is cleared even when the allocation throws, and the copy is zeroed in place (no second managed copy).
            if (buffer != IntPtr.Zero)
            {
                for (var i = 0; i < blob.Length; i++) { Marshal.WriteByte(buffer, i, 0); }
                Marshal.FreeHGlobal(buffer);
            }
            Array.Clear(blob);
        }
    }

    public bool Delete(string target)
    {
        if (CredDeleteW(target, Generic, 0)) { return true; }
        var code = Marshal.GetLastWin32Error();
        return code == NotFound ? false : throw new Win32Exception(code);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WriteCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWriteW(ref WriteCredential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr buffer);
}
