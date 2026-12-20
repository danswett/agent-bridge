using System.Security.Cryptography;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// Agent attachments, slice S1: files an agent sent go to an inbox-owned session by reference, claimed under the sender's principal; a typed
// session takes none yet.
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
    public async Task TypedDelivery_Files_go_to_an_inbox_owned_session_by_reference_under_the_senders_principal()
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
        // The peer the sender put them under is the one the inbox claims them as.
        Assert.Equal(LiteAttachments.Peer(envelope.Body.Principal.Machine, envelope.Body.Principal.Session), peer);
        Assert.Empty(f.Typed);
    }

    [Fact]
    public async Task TypedDelivery_Files_whose_metadata_the_envelope_did_not_sign_are_refused()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();

        var result = await InboxDeliver(f, routed, AnswerOutcome.Queued, lane).DeliverAsync(Envelope("hi"), "hi", TwoFiles, default);

        Assert.Equal((false, LiteCodes.NotReplyTarget), (result.Typed, result.Code));
        Assert.Empty(routed);
    }

    [Fact]
    public async Task TypedDelivery_A_typed_session_refuses_files_before_anything_is_typed()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, owners: new InboxOwned("someone-else"));

        var result = await deliver.DeliverAsync(Bound("hello", TwoFiles), "hello", TwoFiles, default);

        Assert.Equal((false, LiteAttachments.Unsupported), (result.Typed, result.Code));
        Assert.Empty(routed);
        Assert.Empty(f.Typed);
    }
}
