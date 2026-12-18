using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

// A session that ended on one machine, resumed on another (docs/host-transfer.md): the phone
// signs a command for the machine the session is on, asks this machine (the test's host) to
// launch it, and this machine fetches the bundle that machine seals into the relay's blob store
// for it, installs it under an id of its own, and resumes it. Two real hosts through the
// in-process relay, each with its own agent homes.
// A class of its own beside LaunchFlowTests, on its fixture, so that the two run side by side (#479).
[Trait("Category", "Network")]
public sealed class LaunchTransferFlowTests : LaunchFlowFixture
{
    const string AwayId = "0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6";

    // The other machine: its own fixture homes, sources, launcher and transfers.
    sealed class Away(Fixture f, SessionSource source, Device device, SessionTransfers transfers, string events, RemoteAuthorization? authorization) : IAsyncDisposable
    {
        public Fixture F => f;
        public Device Device => device;
        public SessionTransfers Transfers => transfers;
        public string Events => events;

        public async ValueTask DisposeAsync()
        {
            authorization?.Dispose();
            await device.DisposeAsync();
            await source.DisposeAsync();
            transfers.Dispose();
            f.Dispose();
        }
    }

    async Task<Away> AwayAsync(bool serve = true, HttpClient? storage = null, Func<Device, RemoteAuthorization>? policy = null)
    {
        var fa = new Fixture();
        var appAway = Directory.CreateDirectory(Path.Combine(fa.Root, "repos", "app")).FullName;
        var dir = Directory.CreateDirectory(Path.Combine(fa.CopilotHome, "session-state", AwayId)).FullName;
        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), $"id: {AwayId}\ncwd: '{appAway}'\nsummary: Fix the flaky test\n");
        var events = Path.Combine(dir, "events.jsonl");
        File.WriteAllText(events, $"{{\"type\":\"session.start\",\"data\":{{\"sessionId\":\"{AwayId}\"}}}}\n{{\"type\":\"user.message\",\"data\":{{\"content\":\"Fix the flaky test\"}}}}\n");
        var o = fa.Options();
        var awaySource = new SessionSource(new SessionSourceOptions
        {
            CopilotHome = o.CopilotHome,
            ClaudeHome = o.ClaudeHome,
            CodexHome = o.CodexHome,
            ClaudeRegistrationRoots = o.ClaudeRegistrationRoots,
            CodexRegistrationRoots = o.CodexRegistrationRoots,
            UseFileSystemWatcher = false,
            CoalesceInterval = TimeSpan.Zero,
        }, fa.Processes, TimeProvider.System);
        await awaySource.RefreshAsync();
        var device = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "Away host", "host");
        device.Hub.JsonOptions = ProtocolJson.Options;
        var authorization = policy?.Invoke(device);
        authorization?.Attach(device.Hub);
        var transfers = new SessionTransfers(device.Key, Path.Combine(fa.Root, "profile", "transfers"), http: storage) { Trust = authorization };
        var awayLocator = new FakeLocator();
        awayLocator.Installed["copilot"] = @"C:\fake\copilot.exe";
        var launcher = new LaunchService(awaySource, new FakeProbe(), new FakeScreens(), new FakeStarter(fa), awayLocator, new AgencyCatalog(new FakeRunner()), new LaunchServiceOptions
        {
            CopilotHome = fa.CopilotHome,
            ClaudeHome = fa.ClaudeHome,
            CodexHome = fa.CodexHome,
            Config = LaunchConfig.Default with { Workspaces = [new("App", appAway, false)], Transfer = TransferConfig.Default with { Serve = serve } },
            PlatformSupported = true,
            IsSystemDirectory = _ => false,
            Transfers = transfers,
            TransferStaging = transfers.Staging,
        });
        transfers.Launcher = launcher;
        transfers.Attach(device.Relay, device.Hub);
        var service = new SessionService(awaySource, new MachineInfo(device.Id, "Away host", "windows", "0.1.0"), launcher: launcher, transfers: transfers);
        device.Hub.Handler = authorization?.Handler(service) ?? service.HandleAsync;
        return new Away(fa, awaySource, device, transfers, events, authorization);
    }

    // This machine, bringing sessions in.
    SessionTransfers ServeTransfers(Func<LaunchConfig, LaunchConfig>? change = null, RemoteAuthorization? trust = null)
    {
        var transfers = new SessionTransfers(host.Key, Path.Combine(f.Root, "profile", "transfers")) { Trust = trust };
        var launcher = Launcher(Config(change), transfers: transfers);
        transfers.Launcher = launcher;
        transfers.Attach(host.Relay, host.Hub);
        var service = new SessionService(source, new MachineInfo(host.Id, "Test host", "windows", "0.1.0"), launcher: launcher, transfers: transfers);
        host.Hub.Handler = trust?.Handler(service) ?? service.HandleAsync;
        return transfers;
    }

    async Task<SecureChannel> OpenToAsync(Device machine)
    {
        await client.Relay.WaitForPeerAsync(p => p.Id == machine.Id, Patience);
        return await client.Hub.OpenAsync(machine.Id);
    }

    // What the phone sends: the session, where it is, and a command it signed for that machine,
    // naming this one to receive it.
    object Transfer(Away away, SecureChannel toAway, string? to = null, string session = AwayId, P256KeyPair? signer = null)
    {
        var by = signer ?? client.Key;
        var now = DateTimeOffset.UtcNow;
        var command = SignedCommands.Sign(by, toAway.PeerStatic!, new CommandBody
        {
            V = 1,
            Action = TransferProtocol.Action,
            Request = Guid.NewGuid().ToString(),
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(by.Public) },
            Target = new CommandTarget { Machine = away.Device.Id, Session = session },
            To = to ?? host.Id,
            IssuedAt = now.ToUnixTimeSeconds(),
            ExpiresAt = now.AddMinutes(5).ToUnixTimeSeconds(),
        });
        return new { from = away.Device.Id, session, command };
    }

    LocalBlobBackend RelayStore => (LocalBlobBackend)relay.App.Services.GetRequiredService<BlobService>().Backend!;

    static IEnumerable<string> Left(string folder) => Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder) : [];

    [Fact]
    public async Task A_person_pinned_only_at_the_target_cannot_take_a_source_hosts_session_through_a_trusted_carrier()
    {
        RemoteAuthorization? sourcePolicy = null;
        await using var away = await AwayAsync(policy: device =>
        {
            var pins = new TrustedPeerStore(Path.Combine(f.Root, "source-trust"), device.Key.Public, () => device.Relay.AccountId);
            pins.Reset();
            pins.Put(host.Key.Public, TrustedPeerStore.Host, DateTimeOffset.UtcNow.AddHours(1));
            return sourcePolicy = new RemoteAuthorization(true, pins);
        });
        var targetPins = new TrustedPeerStore(Path.Combine(f.Root, "target-trust"), host.Key.Public, () => host.Relay.AccountId);
        targetPins.Reset();
        targetPins.Put(client.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
        targetPins.Put(away.Device.Key.Public, TrustedPeerStore.Host, DateTimeOffset.UtcNow.AddHours(1));
        using var targetPolicy = new RemoteAuthorization(true, targetPins);
        targetPolicy.Attach(host.Hub);
        using var transfers = ServeTransfers(trust: targetPolicy);
        var channel = await OpenAsync();
        object Offered()
        {
            var now = DateTimeOffset.UtcNow;
            return new
            {
                from = away.Device.Id, session = AwayId,
                command = SignedCommands.Sign(client.Key, away.Device.Key.Public, new CommandBody
                {
                    V = 1, Action = TransferProtocol.Action, Request = Guid.NewGuid().ToString(),
                    Principal = new CommandPrincipal { Kind = "user", Device = client.Id },
                    Target = new CommandTarget { Machine = away.Device.Id, Session = AwayId }, To = host.Id,
                    IssuedAt = now.ToUnixTimeSeconds(), ExpiresAt = now.AddMinutes(5).ToUnixTimeSeconds(),
                }),
            };
        }
        var refused = await LaunchAsync(channel, new { agent = "copilot", workspace = "App", transfer = Offered() });
        Assert.Equal("refused", refused.Outcome_);
        Assert.Contains(logged, line => line.Contains("could not be brought from") && line.Contains("signing person is not independently pinned"));
        Assert.Equal(BroughtWords, refused.Reason);
        Assert.Empty(starter.Specs);
        Assert.Empty(RelayStore.Stored);

        sourcePolicy!.Store.Put(client.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
        sourcePolicy.Revalidate();
        var started = await LaunchAsync(channel, new { agent = "copilot", workspace = "App", transfer = Offered() });
        Assert.Equal("started", started.Outcome_);
        Assert.Single(starter.Specs);
        Assert.Empty(RelayStore.Stored);
    }

    [Fact]
    public async Task A_session_that_ended_on_another_machine_is_brought_here_under_an_id_of_its_own_and_resumed_in_the_workspace_chosen()
    {
        await using var away = await AwayAsync();
        var transfers = ServeTransfers();
        var toAway = await OpenToAsync(away.Device);
        Assert.Contains(TransferProtocol.ServeCapability, await CapabilitiesAsync(toAway));
        var offered = await RequestAsync(toAway, LaunchProtocol.Options, new { });
        Assert.Contains(AwayId, offered.GetProperty("resumable").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        var ch = await OpenAsync();
        Assert.Contains(TransferProtocol.Capability, await CapabilitiesAsync(ch));
        var original = File.ReadAllText(away.Events);

        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", prompt = "carry on", transfer = Transfer(away, toAway) });

        Assert.Equal("started", o.Outcome_);
        Assert.NotNull(o.Session);
        Assert.NotEqual(AwayId, o.Session);
        var spec = Assert.Single(starter.Specs);
        Assert.Equal(app, spec.WorkingDirectory);
        Assert.Equal(o.Session, spec.Arguments[spec.Arguments.ToList().IndexOf("--session-id") + 1]);
        Assert.Equal("carry on", spec.Arguments[^1]);
        Assert.Equal(o.Session, o.Launched.GetProperty("resume").GetString());
        Assert.Equal((away.Device.Id, AwayId), (o.Launched.GetProperty("transfer").GetProperty("from").GetString(), o.Launched.GetProperty("transfer").GetProperty("session").GetString()));
        // The conversation, as its own session here.
        var installed = File.ReadAllText(Path.Combine(f.CopilotHome, "session-state", o.Session!, "events.jsonl"));
        Assert.Contains("Fix the flaky test", installed);
        Assert.Contains(o.Session!, installed);
        Assert.DoesNotContain(AwayId, installed);
        // The original stays exactly as it was, still resumable where it is.
        Assert.Equal(original, File.ReadAllText(away.Events));
        // Nothing is left in the blob store or either machine's staging.
        Assert.Empty(RelayStore.Stored);
        Assert.Empty(Left(transfers.Staging));
        Assert.Empty(Left(away.Transfers.Staging));
    }

    [Fact]
    public async Task A_command_is_carried_out_once_for_the_machines_it_names_and_by_a_machine_that_hands_its_sessions_on()
    {
        await using var away = await AwayAsync();
        ServeTransfers();
        var toAway = await OpenToAsync(away.Device);
        var ch = await OpenAsync();
        var transfer = Transfer(away, toAway);
        Assert.Equal("started", (await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer })).Outcome_);

        // The same command again, in another press: one press is one transfer.
        var again = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer });
        Assert.Equal("refused", again.Outcome_);
        AssertNotBrought(again.Reason, "that command has been carried out already; press again");

        // Signed for another machine to receive it: this one will not carry it.
        var elsewhere = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway, to: client.Id) });
        AssertNotBrought(elsewhere.Reason, "the signed command is not for this launch");

        // Signed by another device than the one asking.
        using var stranger = P256KeyPair.Generate();
        AssertNotBrought((await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway, signer: stranger) })).Reason, "the signed command is not for this launch");

        // A session the other machine does not offer for resume cannot be asked for by name.
        var unknown = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway, session: Guid.NewGuid().ToString()) });
        AssertNotBrought(unknown.Reason, "that session is not one its machine offers (it is not on its resume list)");

        Assert.Single(starter.Specs);
        Assert.Empty(RelayStore.Stored);
    }

    // Storage that takes the connection and then never answers.
    sealed class StallingStorage : HttpMessageHandler
    {
        public int Uploads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Uploads);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task A_machine_whose_upload_stalls_gives_up_in_time_keeping_neither_the_bundle_nor_its_sending_slot()
    {
        var storage = new StallingStorage();
        await using var away = await AwayAsync(storage: new HttpClient(storage) { Timeout = Timeout.InfiniteTimeSpan });
        away.Transfers.SendFor = TimeSpan.FromSeconds(1);
        ServeTransfers();
        var toAway = await OpenToAsync(away.Device);
        var ch = await OpenAsync();

        // More than the two it sends at once: a slot held by a stalled upload would make the
        // third wait, and then say the machine is busy sending.
        for (var i = 0; i < 3; i++)
        {
            var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway) });
            Assert.Equal("refused", o.Outcome_);
            AssertNotBrought(o.Reason, "the bundle could not be uploaded in time; try again");
        }
        // Stalled in storage, not before it (a slow machine can spend the second packing).
        Assert.InRange(storage.Uploads, 1, 3);
        Assert.Empty(Left(away.Transfers.Staging));
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task A_machine_that_cannot_prepare_its_transfer_folder_says_so_and_gives_back_its_sending_slot()
    {
        await using var away = await AwayAsync();
        ServeTransfers();
        var toAway = await OpenToAsync(away.Device);
        var ch = await OpenAsync();
        if (Directory.Exists(away.Transfers.Staging)) { Directory.Delete(away.Transfers.Staging, recursive: true); }
        Directory.CreateDirectory(Path.GetDirectoryName(away.Transfers.Staging)!);
        File.WriteAllText(away.Transfers.Staging, "in the way");

        // More than its two sending slots: each failure must give its slot back.
        for (var i = 0; i < 3; i++)
        {
            var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway) });
            Assert.Equal("refused", o.Outcome_);
            AssertNotBrought(o.Reason, "this machine's transfer folder could not be prepared");
        }
        File.Delete(away.Transfers.Staging);
        Assert.Equal("started", (await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway) })).Outcome_);
    }
    [Fact]
    public async Task A_transfer_refused_for_its_prompt_leaves_no_copy_here()
    {
        await using var away = await AwayAsync();
        // An npm-installed agent runs through cmd.exe, whose command line is 8,191 characters.
        locator.Installed["copilot"] = @"C:\fake\copilot.cmd";
        var transfers = ServeTransfers();
        var toAway = await OpenToAsync(away.Device);
        var ch = await OpenAsync();
        var sessions = Path.Combine(f.CopilotHome, "session-state");
        var before = Left(sessions).ToList();

        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", prompt = new string('x', 10_000), transfer = Transfer(away, toAway) });

        Assert.Equal("refused", o.Outcome_);
        Assert.StartsWith("the prompt is too long to start", o.Reason);
        Assert.Equal("bad-argument", o.Code);
        Assert.Equal(before, Left(sessions).ToList());
        Assert.Empty(Left(transfers.Staging));
        Assert.Empty(RelayStore.Stored);
    }
    // A relay that drops while the other machine is being asked.
    sealed class DroppedRelay : ISessionFetcher
    {
        public string? Unavailable => null;

        public Task<FetchedBundle> FetchAsync(LaunchTransfer transfer, string peer, long maxBytes, CancellationToken cancellationToken) =>
            throw new System.Net.WebSockets.WebSocketException("the relay went away");
    }

    [Fact]
    public async Task A_transfer_that_fails_in_a_way_nobody_expected_leaves_its_attachments_free_for_another_launch()
    {
        using var store = new AttachmentStore(new AttachmentOptions { StagingRoot = Path.Combine(f.Root, "attachments") }, sweep: false);
        var launcher = Launcher(Config(), fetcher: new DroppedRelay(), attachments: store);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var file = Guid.NewGuid().ToString();
        store.Start("phone", new() { Attachment = file, Name = "shot.png", Size = png.Length, Sha256 = Attachments.Base64Url(System.Security.Cryptography.SHA256.HashData(png)) });
        store.Chunk("phone", new() { Attachment = file, Offset = 0, Data = Convert.ToBase64String(png) });

        var result = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(),
            Agent = "copilot",
            Workspace = "App",
            Transfer = new LaunchTransfer { From = new string('a', 32), Session = AwayId, Command = new SignedCommand { Body = "e30", By = "AA", Mac = "AA" } },
            Attachments = [new() { Id = file }],
        }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("the machine couldn't start the session", result.Reason);
        Assert.DoesNotContain("the relay went away", result.Reason);
        Assert.Contains(logged, line => line.Contains("the relay went away"));
        var (claim, problem) = store.Claim("phone", [new() { Id = file }]);
        Assert.Null(problem);
        Assert.NotNull(claim);
        Assert.Empty(starter.Specs);
    }
    [Fact]
    public async Task A_machine_of_the_account_cannot_sign_for_itself_and_take_another_machines_sessions()
    {
        await using var away = await AwayAsync();
        var token = relay.TokenFor(1, "octo");
        await using var rogue = await relay.ConnectAsync(token, "Rogue host", "host");
        rogue.Hub.JsonOptions = ProtocolJson.Options;
        await rogue.Relay.WaitForPeerAsync(p => p.Id == away.Device.Id, Patience);
        var ch = await rogue.Hub.OpenAsync(away.Device.Id);

        // Straight to the machine the session is on, as a machine would, with nobody pressing.
        async Task<string> AskAsync(P256KeyPair signer)
        {
            var now = DateTimeOffset.UtcNow;
            var command = SignedCommands.Sign(signer, ch.PeerStatic!, new CommandBody
            {
                V = 1,
                Action = TransferProtocol.Action,
                Request = Guid.NewGuid().ToString(),
                Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(signer.Public) },
                Target = new CommandTarget { Machine = away.Device.Id, Session = AwayId },
                To = rogue.Id,
                IssuedAt = now.ToUnixTimeSeconds(),
                ExpiresAt = now.AddMinutes(5).ToUnixTimeSeconds(),
            });
            var response = await ch.RequestAsync(TransferProtocol.Op, new TransferRequest { Command = command });
            Assert.False(response.GetProperty("ok").GetBoolean(), response.GetRawText());
            return response.GetProperty("error").GetString()!;
        }

        // With its own key: the MAC is good, and names it as the person.
        Assert.StartsWith("a machine cannot ask for a session on its own say-so", await AskAsync(rogue.Key));
        // With a key it made, that no device of the account is using.
        using var made = P256KeyPair.Generate();
        Assert.StartsWith("the device that signed the command is not connected to the relay now", await AskAsync(made));
        // With a key connected to the relay, but as a machine.
        await using var second = await relay.ConnectAsync(token, "Second host", "host", made);
        await away.Device.Relay.WaitForPeerAsync(p => p.Id == second.Id, Patience);
        Assert.Equal("the command was signed by a machine, not a person's device", await AskAsync(made));

        Assert.Empty(RelayStore.Stored);
        Assert.Empty(Left(away.Transfers.Staging));
    }
    const string BroughtWords = "the session couldn't be brought from the other machine";

    // The other machine's own words are in the host's log, never in what the person is told.
    void AssertNotBrought(string? reason, string theirWords)
    {
        Assert.Equal(BroughtWords, reason);
        Assert.Contains(logged, line => line.Contains("could not be brought from") && line.Contains(theirWords));
    }

    [Fact]
    public async Task Nothing_moves_from_a_machine_that_does_not_hand_its_sessions_on_or_to_one_that_does_not_take_them()
    {
        await using var away = await AwayAsync(serve: false);
        ServeTransfers();
        var toAway = await OpenToAsync(away.Device);
        Assert.DoesNotContain(TransferProtocol.ServeCapability, await CapabilitiesAsync(toAway));
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway) });
        Assert.Equal("refused", o.Outcome_);
        AssertNotBrought(o.Reason, "this machine does not hand its sessions to other machines (launch.transfer.serve in its config)");

        ServeTransfers(c => c with { Transfer = TransferConfig.Default with { Receive = false } });
        Assert.DoesNotContain(TransferProtocol.Capability, await CapabilitiesAsync(ch));
        Assert.Equal("bringing sessions from other machines is turned off here (launch.transfer.receive in the host's config)",
            (await LaunchAsync(ch, new { agent = "copilot", workspace = "App", transfer = Transfer(away, toAway) })).Reason);

        // And a transfer must say where it opens: the session's own folder is on the other machine.
        ServeTransfers();
        Assert.Equal("a session from another machine has no folder here; name the workspace it opens in",
            (await LaunchAsync(ch, new { agent = "copilot", transfer = Transfer(away, toAway) })).Reason);
        Assert.Empty(starter.Specs);
    }
}
