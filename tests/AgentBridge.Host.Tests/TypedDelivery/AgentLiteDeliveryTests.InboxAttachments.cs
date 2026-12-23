using System.Security.Cryptography;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// Agent attachments: files an agent sent go to an inbox-owned session by reference (S1), or straight to an idle typed session, never through
// the lane (S3); either way claimed under the sender's principal.
public sealed partial class AgentLiteDeliveryTests
{
    static readonly IReadOnlyList<LiteFile> TwoFiles =
    [
        new("0b8e5b52-4f1e-4c0e-9d0a-111111111111", "notes.txt", 12, Attachments.Base64Url(new byte[32])),
        new("0b8e5b52-4f1e-4c0e-9d0a-222222222222", "shot.png", 34, Attachments.Base64Url(new byte[32])),
    ];

    static VerifiedEnvelope Bound(string text, IReadOnlyList<LiteFile> files)
    {
        var plain = Envelope(text);
        return new VerifiedEnvelope(plain.Body with { DataSha256 = Attachments.Base64Url(SHA256.HashData(LiteAttachments.Bind(text, files))) }, []);
    }

    [Fact]
    public async Task Files_go_to_an_inbox_owned_session_by_reference_under_the_senders_principal()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, AnswerOutcome.Queued, lane);
        var envelope = Bound("see these", TwoFiles);

        var result = await deliver.DeliverAsync(envelope, "see these", TwoFiles, default);

        Assert.Equal(LiteKind.Queued, result.Outcome);
        var (mail, peer) = Assert.Single(routed);
        Assert.Equal(TwoFiles.Select(x => x.Id), mail.Attachments!.Select(a => a.Id));
        // What the message signed goes with each reference, so the claim takes only the very file it names.
        Assert.Equal(TwoFiles.Select(x => new AttachmentFacts(x.Name, x.Size, x.Sha256)), mail.Attachments!.Select(a => a.Signed));
        // The peer the sender put them under is the one the inbox claims them as.
        Assert.Equal(LiteAttachments.Peer(envelope.Body.Principal.Machine, envelope.Body.Principal.Session), peer);
        Assert.Empty(f.Typed);
    }

    [Fact]
    public async Task Files_whose_metadata_the_envelope_did_not_sign_are_refused()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();

        var result = await InboxDeliver(f, routed, AnswerOutcome.Queued, lane).DeliverAsync(Envelope("hi"), "hi", TwoFiles, default);

        Assert.Equal((false, LiteCodes.NotReplyTarget), (result.Typed, result.Code));
        Assert.Empty(routed);
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    public async Task Files_go_to_an_idle_typed_session_directly_under_the_senders_principal_never_through_the_lane(AgentKind agent)
    {
        var f = new Fixture { Agent = agent, Rows = agent == AgentKind.Claude ? ClaudeBox : EmptyBox };
        // A strict Copilot target refuses files (below); an allow-all one takes them directly.
        if (agent == AgentKind.Copilot) { f.LaunchGranted(); } else { f.Launch(LaunchProtocol.Ask); }
        using var lane = Composition(f);
        var envelope = Bound("hello", TwoFiles);

        var result = await f.Build(composition: lane).DeliverAsync(envelope, "hello", TwoFiles, default);

        Assert.True(result.Typed);
        var typed = Assert.Single(f.Typed);
        Assert.Equal(TwoFiles.Select(x => x.Id), typed.Attachments!.Select(a => a.Id));
        Assert.Equal(TwoFiles.Select(x => new AttachmentFacts(x.Name, x.Size, x.Sha256)), typed.Attachments!.Select(a => a.Signed));
        // Idle only: nothing queued behind a working agent. Claude's goes through the fenced handoff, @path mentions and all, into a
        // positively empty box (#7670 review).
        Assert.Equal(agent == AgentKind.Claude, typed.HandoffText is not null);
        Assert.Equal(agent == AgentKind.Claude, typed.RequireEmptyBox);
        Assert.True(typed.RequireIdle);
        Assert.Equal(LiteAttachments.Peer(envelope.Body.Principal.Machine, envelope.Body.Principal.Session), f.LastPeer);
        Assert.Empty(f.Plans);
    }

    [Fact]
    public async Task A_codex_session_refuses_files_before_anything_is_typed()
    {
        var f = new Fixture { Agent = AgentKind.Codex }; f.Launch(LaunchProtocol.Ask);

        var result = await f.Build().DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, LiteAttachments.Unsupported), (result.Typed, result.Code));
        Assert.Empty(f.Typed);
    }

    [Fact]
    public async Task A_strict_copilot_session_refuses_files_since_its_handoff_cannot_fence_them()
    {
        var f = new Fixture { Rows = EmptyBox }; f.Launch(LaunchProtocol.Ask);

        var result = await f.Build().DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, LiteAttachments.Unsupported), (result.Typed, result.Code));
        Assert.Empty(f.Typed);
    }

    [Fact]
    public async Task A_request_the_lane_already_holds_is_never_retried_with_files()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane);
        await deliver.DeliverAsync(Envelope("hello"), "hello", default);
        var before = f.Typed.Count;

        var result = await deliver.DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, LiteAttachments.Unsupported), (result.Typed, result.Code));
        Assert.Equal(before, f.Typed.Count);
    }

    [Fact]
    public async Task A_request_the_journal_names_is_never_retried_with_files_with_the_lane_off()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // After a restart with the lane off nothing is built, but the journal still names the request it accepted.
            File.WriteAllText(Path.Combine(folder, "delivery.jsonl"), $"{{\"request\":\"{Req}\"}}\n");
            using var lane = Composition(f, flag: false, folder: folder);

            var result = await f.Build(composition: lane).DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

            Assert.Equal((false, LiteAttachments.Unsupported), (result.Typed, result.Code));
            Assert.Empty(f.Typed);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task A_file_the_replier_could_not_claim_is_refused_as_failed_with_its_reason()
    {
        var f = new Fixture { Outcome = AnswerOutcome.Refused, KeysGo = false, AttachmentFailed = true, Reason = "attachment notes.txt has not finished arriving" }; f.LaunchGranted();

        var result = await f.Build().DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, $"{LiteAttachments.Failed}: attachment notes.txt has not finished arriving"), (result.Typed, result.Code));
    }

    // #8437: the replier says a file failed; its words are not parsed.
    [Fact]
    public async Task A_typed_file_refusal_is_failed_even_when_its_reason_never_says_attachment()
    {
        var f = new Fixture { Outcome = AnswerOutcome.Refused, KeysGo = false, AttachmentFailed = true, Reason = "image.png is not a PNG" }; f.LaunchGranted();

        var result = await f.Build().DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, $"{LiteAttachments.Failed}: image.png is not a PNG"), (result.Typed, result.Code));
    }

    [Fact]
    public async Task A_refusal_that_only_mentions_an_attachment_is_not_called_failed()
    {
        var f = new Fixture { Outcome = AnswerOutcome.Refused, KeysGo = false, Reason = "the attachment pane is open in the session" }; f.LaunchGranted();

        var result = await f.Build().DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.False(result.Typed);
        Assert.DoesNotContain(LiteAttachments.Failed, result.Code);
    }

    // #8437: a text send of the same request arriving while the direct one waits for the typing slot is not admitted beside it.
    [Fact]
    public async Task A_direct_send_in_flight_keeps_its_request_out_of_the_lane()
    {
        var f = new Fixture(); f.LaunchGranted();
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane);
        LiteDelivery? text = null;
        f.OnWait = _ => { f.OnWait = null; text = deliver.DeliverAsync(Envelope("hello"), "hello", default).GetAwaiter().GetResult(); };

        var direct = await deliver.DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.True(direct.Typed, $"{direct.Outcome}/{direct.Code} text={text?.Outcome}/{text?.Code}");
        Assert.NotNull(text);
        Assert.NotEqual(LiteKind.Pending, text!.Outcome);
        Assert.False(lane.HasPending(Target));
    }

    // #8710: a direct send that claims the request while the lane reads the composer yields, so the two never both deliver it.
    [Fact]
    public async Task A_direct_send_yields_to_a_lane_send_reading_the_composer()
    {
        var f = new Fixture(); f.LaunchGranted();
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane);
        LiteDelivery? direct = null;
        f.OnReadScreen = () => { f.OnReadScreen = null; direct = deliver.DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default).GetAwaiter().GetResult(); };

        var text = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.NotNull(direct);
        Assert.False(direct!.Typed, $"{direct.Outcome}/{direct.Code} text={text.Outcome}/{text.Code}");
        Assert.Equal(LiteCodes.Busy, direct.Code);
        Assert.Equal(LiteKind.Pending, text.Outcome);
    }

    // #8710 review: a lane already inside Offer reads directs in its Current fence. A direct claim it refuses must never show there, or
    // the lane journals authorityChanged, the direct then sees the binding and yields too, and that request is never delivered.
    [Fact]
    public void A_direct_claim_the_lane_refuses_is_never_seen_by_the_lane()
    {
        var deliver = new Fixture().Build();
        var request = Guid.NewGuid();
        Assert.True(deliver.ClaimLane(request));

        Assert.False(deliver.ClaimDirect(request, new object()));

        Assert.False(deliver.DirectHeld(request));
    }

    // The other order, which the reservation leaves only a moment for: once the lane binds the request, the direct send's last fence is false.
    [Fact]
    public async Task A_direct_sends_last_fence_fails_once_the_lane_binds_its_request()
    {
        var f = new Fixture(); f.LaunchGranted();
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane);
        Assert.True((await deliver.DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default)).Typed);
        var fence = f.LastReply!.StillCurrent!;
        Assert.True(fence());

        Assert.Equal(LiteKind.Pending, (await deliver.DeliverAsync(Envelope("hello"), "hello", default)).Outcome);

        Assert.False(fence());
    }

    // #8710: a replay query is never a direct send, so it takes no reservation: with files it is still the replay refusal, and holds nothing.
    [Fact]
    public async Task A_replay_query_with_files_is_refused_as_replay_and_holds_no_reservation()
    {
        var f = new Fixture(); f.LaunchGranted();
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane);

        var query = await ((ILiteReplayQuery)deliver).QueryAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, LiteReceiver.Replay), (query.Typed, query.Code));
        Assert.True((await deliver.DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default)).Typed);
    }
}
