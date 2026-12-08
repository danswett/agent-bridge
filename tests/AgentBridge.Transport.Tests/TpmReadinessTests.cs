using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class TpmReadinessTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), $"tpm-readiness-{Guid.NewGuid():N}");
    readonly FakeTimeProvider time = new();
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly ConcurrentQueue<string?> states = new();
    int opens, creates;
    bool ready;
    string Folder => Path.Combine(root, "p");
    const string Reference = "{\"Storage\":\"tpm\",\"Name\":\"existing-device\"}";

    void Existing()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "device-key.json"), Reference);
    }

    [SupportedOSPlatform("windows")]
    Identity Load() => Identity.Load("p", null, root, (folder, prefer) =>
        DeviceKeys.LoadOrCreate(folder, prefer, name =>
        {
            Assert.Equal("existing-device", name);
            opens++;
            if (!ready) { throw new CryptographicException(DeviceKeyNotReadyException.DeviceNotReady); }
            return key;
        }, (_, _) => { creates++; throw new InvalidOperationException("must not create a key"); }));

    [WindowsFact("Fake TPM provider exercises the Windows key-reference path only")]
    [SupportedOSPlatform("windows")]
    public async Task Not_ready_keeps_identity_pending_reports_hresult_and_recovers_without_creation()
    {
        Existing();
        using var stop = new CancellationTokenSource();
        var loading = Identity.LoadWhenReadyAsync(Load, states.Enqueue, time, stop.Token);
        try
        {
            Assert.False(loading.IsCompleted);
            Assert.Equal("TPM not ready (0x80090030)", Assert.Single(states));
            AssertUnchanged();
            ready = true;
            time.Advance(TimeSpan.FromSeconds(1));
            var identity = await loading.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(key, identity.Key);
            Assert.Equal(KeyStorage.Tpm, identity.Storage);
            Assert.Null(states.Last());
            Assert.Equal(2, opens);
            AssertUnchanged();
        }
        finally { stop.Cancel(); }
    }

    [WindowsFact("Fake TPM; fake time, never the real provider")]
    [SupportedOSPlatform("windows")]
    public async Task Persistent_not_ready_has_capped_backoff_cancels_and_never_replaces_the_key()
    {
        Existing();
        using var stop = new CancellationTokenSource();
        var loading = Identity.LoadWhenReadyAsync(Load, states.Enqueue, time, stop.Token);
        try
        {
            foreach (var seconds in new[] { 1, 2, 4, 8, 16, 30, 30 })
            {
                var before = opens;
                time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
                Assert.Equal(before, opens);
                time.Advance(TimeSpan.FromMilliseconds(1));
                await Eventually(() => states.Count == before + 1);
                AssertUnchanged();
                Assert.False(loading.IsCompleted);
            }
        }
        finally { stop.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        Assert.All(states, s => Assert.Equal("TPM not ready (0x80090030)", s));
        AssertUnchanged();
    }

    [WindowsFact("Fake provider: missing key is a permanent error, not TPM not ready")]
    [SupportedOSPlatform("windows")]
    public async Task A_missing_existing_key_does_not_retry_or_create_a_replacement()
    {
        Existing();
        var error = new CryptographicException(unchecked((int)0x80090016));
        await Assert.ThrowsAsync<CryptographicException>(() => Identity.LoadWhenReadyAsync(
            () => Identity.Load("p", null, root, (folder, prefer) =>
                DeviceKeys.LoadOrCreate(folder, prefer, _ => throw error, (_, _) => { creates++; return key; })),
            states.Enqueue, time, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(states);
        AssertUnchanged();
    }

    [WindowsFact("Pure fake provider status; no TPM calls")]
    [SupportedOSPlatform("windows")]
    public void A_not_ready_provider_probe_is_not_an_absent_TPM_or_permission_to_choose_software()
    {
        var error = Assert.Throws<DeviceKeyNotReadyException>(() => TpmP256.Availability(DeviceKeyNotReadyException.DeviceNotReady));
        Assert.Equal(DeviceKeyNotReadyException.DeviceNotReady, error.HResult);
    }

    [Fact]
    public void Hardware_only_facts_report_not_ready_but_do_not_hide_permanent_probe_errors()
    {
        var waiting = new DeviceKeyNotReadyException(new CryptographicException(DeviceKeyNotReadyException.DeviceNotReady));
        Assert.Equal(DeviceKeyNotReadyException.StatusDetail, new TpmFactAttribute(() => throw waiting).Skip);
        var permanent = new CryptographicException(unchecked((int)0x80090016));
        Assert.Same(permanent, Assert.Throws<CryptographicException>(() => new TpmFactAttribute(() => throw permanent)));
    }

    [WindowsFact("Fake native creation and initialization; never a real TPM key")]
    [SupportedOSPlatform("windows")]
    public void Not_ready_after_native_creation_preserves_the_reference_and_reopens_the_same_key() => FreshCreation(true);

    [WindowsFact("Fake native creation and initialization; never a real TPM key")]
    [SupportedOSPlatform("windows")]
    public void Not_ready_before_native_creation_retries_creation_without_a_false_reference() => FreshCreation(false);

    [SupportedOSPlatform("windows")]
    void FreshCreation(bool created)
    {
        string? nativeName = null;
        DeviceKey LoadFresh() => DeviceKeys.LoadOrCreate(Folder, KeyStorage.Tpm,
            name => { opens++; Assert.Equal(nativeName, name); return key; },
            (name, persist) =>
            {
                creates++;
                if (created || ready) { nativeName = name; persist(); }
                if (!ready) { throw new CryptographicException(DeviceKeyNotReadyException.DeviceNotReady); }
                return key;
            });
        Assert.Throws<DeviceKeyNotReadyException>(() => LoadFresh());
        var reference = Path.Combine(Folder, "device-key.json");
        Assert.Equal(created, File.Exists(reference));
        ready = true;
        var loaded = LoadFresh();
        Assert.Same(key, loaded.Key);
        Assert.Equal(nativeName, loaded.TpmKeyName);
        Assert.Equal(created ? 1 : 2, creates);
        Assert.Equal(created ? 1 : 0, opens);
        Assert.False(File.Exists(Path.Combine(Folder, "key.json")));
        Assert.False(File.Exists(Path.Combine(Folder, "device-key.dpapi")));
    }

    void AssertUnchanged()
    {
        Assert.Equal(0, creates);
        Assert.Equal(Reference, File.ReadAllText(Path.Combine(Folder, "device-key.json")));
        Assert.False(File.Exists(Path.Combine(Folder, "key.json")));
        Assert.False(File.Exists(Path.Combine(Folder, "device-key.dpapi")));
    }

    static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) { await Task.Delay(1, timeout.Token); }
    }

    public void Dispose()
    {
        key.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }
}
