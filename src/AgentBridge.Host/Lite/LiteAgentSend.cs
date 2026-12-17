using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// Correlation is the S12a reply marker id when the send asked for a reply and the marker remains (#5658).
// NothingSent is true only on a refusal this host made before anything left it: an expects-reply one (#5910) or sender custody (#6399).
public sealed record LiteSendReply(string Outcome, string? Code, string Request, Guid? Correlation = null, string? Attention = null, bool? NothingSent = null, DateTimeOffset? At = null, Guid? ReplyTo = null, int? RetryAfter = null);

// The agent.send pipe op: an agent that passed agent.hello asks its host to send text to a
// session on another of the person's machines (AP5-lite L7, #1355). The sender is whoever the
// connection's credential says it is; nothing in the request names or changes that.
public static partial class LiteAgentSend
{
    public const string Op = "agent.send";
    public const int MaxText = 4096;
    public const long MaxSentAge = 86400, SentAtSkew = 120;

    public static async Task<object?> HandleAsync(AgentCredentials? credentials, ILiteSender? sender, IProtocolChannel channel, JsonElement data, CancellationToken ct = default, bool? windows = null, Func<AgentAuditEntry, string?, bool>? appendAttempt = null, TimeProvider? clock = null, ReplyMarkers? replies = null, string? longMessages = null)
    {
        credentials?.CheckScriptOperation(channel, Op);
        if (credentials is null || !(windows ?? OperatingSystem.IsWindows()))
        {
            throw new InvalidOperationException("refused: agent.send isn't available on this host");
        }
        if (credentials.Of(channel) is not { } caller)
        {
            throw new InvalidOperationException("refused: agent.send is for an agent connection that has passed agent.hello");
        }
        // The connection alone supplies the principal; priority is a request, never authority.
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("refused: badRequest: agent.send needs machine, session and text"); }
        var machine = Field(data, "machine");
        var session = Field(data, "session");
        var text = Field(data, "text");
        var hasLong = data.TryGetProperty("longText", out var longValue);
        var priority = DeliveryPriorityRequest.Read(data);
        string? request = null;
        if (data.TryGetProperty("request", out var id) &&
            (id.ValueKind != JsonValueKind.String || !AgentLiteSender.ValidRequest(request = id.GetString())))
        { throw new ArgumentException("refused: badRequest: request must be a nonempty lowercase UUID in D format"); }
        // Each agent.send is a new sealed envelope (signed lifetime at most two minutes), so a tool that retries a busy send over
        // minutes may pass the time of its FIRST request and keep it on every retry (#4435). Optional, additive, and only for ordering
        // and display: Unix seconds, at most two minutes ahead and a day old, else ignored (the send goes as if none was given).
        long? sentAt = null;
        if (data.TryGetProperty("sentAt", out var sent) && sent.ValueKind == JsonValueKind.Number && sent.TryGetInt64(out var at))
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
            if (at <= now + SentAtSkew && at >= now - MaxSentAge) { sentAt = at; }
        }
        if (machine is null || !Wire.IsDeviceId(machine)) { throw new ArgumentException(AgentLiteSender.MachineRefusal(machine, AgentLiteSender.BadMachine, "must be an exact device ID; names never route")); }
        if (session is null || !SessionPattern().IsMatch(session)) { throw new ArgumentException("refused: badSession: session is agent_bridge_ and 16 lowercase hex digits"); }
        LiteLongText? longText = null;
        if (hasLong)
        {
            if (data.TryGetProperty("text", out _)) { throw new ArgumentException("refused: badText: text and longText go alone, never together; nothing was sent"); }
            (longText, var hex) = await CheckLongTextAsync(longValue, machine, session, longMessages, ct);
            text = $"long text: {longText.Chars} characters, sha256 {hex}";
        }
        if (text is null || text.Length == 0) { throw new ArgumentException("refused: badText: text is required"); }
        if (text.Length > MaxText) { throw new ArgumentException($"refused: textTooLong: text is over {MaxText} characters"); }
        if (string.IsNullOrWhiteSpace(text) || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
        {
            throw new ArgumentException("refused: badText: text must not be blank or hold control characters other than tab, CR and LF");
        }
        // S12b: the marker binds this caller's canonical session and live incarnation to the addressee's full session id, which
        // must name the routed node. A script or unbound caller has nothing to bind, so it is refused before anything is written.
        // Any value but a JSON boolean is refused: "true", 1 or null must not quietly become a send with no reply tracking.
        var expects = false;
        if (data.TryGetProperty("expectsReply", out var flag))
        {
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new ArgumentException("refused: badExpectsReply: expectsReply must be true or false; nothing was sent");
            }
            expects = flag.ValueKind == JsonValueKind.True;
        }
        var addressee = Field(data, "sessionId");
        Guid? replyTo = null;
        if (data.TryGetProperty("replyTo", out var reply) &&
            (reply.ValueKind != JsonValueKind.String || !AgentLiteSender.ValidRequest(reply.GetString())))
        { throw new ArgumentException("refused: badReplyTo: replyTo must be a nonempty lowercase UUID in D format; nothing was sent"); }
        if (data.TryGetProperty("replyTo", out reply)) { replyTo = Guid.Parse(reply.GetString()!); }
        if (replyTo is not null && (caller.Kind != "session" || !FleetSessionId.IsCanonical(caller.Session)))
        { throw new InvalidOperationException("refused: replyUnbound: only a bound agent session can reply; nothing was sent"); }
        if (expects && (caller.Kind != "session" || !FleetSessionId.IsCanonical(caller.Session) || caller.RootPid <= 0 ||
            caller.RootStartUtc <= DateTimeOffset.UnixEpoch))
        {
            throw new InvalidOperationException("refused: replyUnbound: only an agent session with a full session id can expect a reply; nothing was sent");
        }
        if (expects && FleetSessionId.ForNode(addressee, session) is null)
        {
            throw new ArgumentException("refused: badSessionId: expectsReply needs the addressee's full sessionId for this session; nothing was sent");
        }
        if (expects && replies is null) { throw new InvalidOperationException("refused: replyUnavailable: this host keeps no reply markers; nothing was sent"); }
        // send --role (#6866, R2b): the seat the caller resolved the target through. Not authority: the relay admits the put only if
        // that seat, at that epoch, is held by this session on this host, and a send not carried by the relay route ignores it.
        RoleSeatPut? seat = null;
        var hasRole = data.TryGetProperty("roleId", out var roleId);
        var hasEpoch = data.TryGetProperty("epoch", out var epochValue);
        if (hasRole || hasEpoch)
        {
            if (!hasRole || !hasEpoch || roleId.ValueKind != JsonValueKind.String || roleId.GetString() is not { } seatId || !Guid.TryParseExact(seatId, "D", out var parsed)
                || parsed.ToString("D") != seatId || epochValue.ValueKind != JsonValueKind.Number || !epochValue.TryGetInt32(out var epoch) || epoch < 1)
            { throw new ArgumentException("refused: badRoleSeat: roleId and epoch go together, a lowercase role seat id and an epoch from 1; nothing was sent"); }
            // The relay admits by the holder's full session id: the caller names it (sessionId), and it must be the routed node's.
            if (FleetSessionId.ForNode(addressee, session) is not { } holder || !FleetSessionId.IsCanonical(holder))
            { throw new ArgumentException("refused: badRoleSeat: a role seat needs the holder's full sessionId for this session; nothing was sent"); }
            seat = new RoleSeatPut(seatId, epoch, holder);
        }
        var files = Files(data);
        // This local audit attempt id remains distinct from the caller's optional relay request id.
        var attempt = new AgentAuditEntry("out", Guid.NewGuid().ToString("D"), credentials.PrincipalOf(caller),
            caller.Chain, Op, $"{machine}/{session}", "attempted");
        bool written;
        try { written = appendAttempt?.Invoke(attempt, text) == true; }
        catch (Exception) { throw AuditUnavailable(); }
        if (!written) { throw AuditUnavailable(); }
        Guid? correlation = null;
        if (expects)
        {
            try { correlation = replies!.Expect(caller, machine, addressee!); }
            catch (Exception)
            {
                AppendTerminal("refused");
                throw;
            }
        }
        // #7151: the caller's checked full id for this node is the envelope's target: a held agent's node id never resolves at the receiver
        // (LiteDeliver.FromNodeId), a full id still does, under its own account, incarnation and effect fences. A seat-fenced send keeps the
        // node, which the relay admits as the holder's routed node; the audit and any reply marker are bound as before.
        var target = seat is null ? FleetSessionId.ForNode(addressee, session) ?? session : session;
        LiteOutcome outcome;
        try { outcome = await (sender ?? new LiteOffSender()).SendAsync(caller, new LiteSendInput(machine, target, text, sentAt, priority.Priority, priority.Reason, request, priority.Topic, replyTo) { Seat = seat, Files = files, LongText = longText }, ct); }
        catch (Exception)
        {
            AppendTerminal("unconfirmed");
            throw;
        }
        var name = outcome.Kind.ToString().ToLowerInvariant();
        // Proven not sent (off, undeliverable, or a refusal this host made before anything left it): withdraw the fresh marker,
        // before the terminal audit so its failure cannot keep one. The reply carries the id exactly while the marker remains.
        // Any receiver refusal may follow typed keys (a delivery fault, a MayHaveBeenSent refusal reported as busy), so it keeps
        // the marker and reads unconfirmed: never resend. Marker expiry is #6430's; busy refusals keep markers until then.
        if (correlation is { } marker)
        {
            if (outcome.Kind is LiteKind.Off or LiteKind.Undeliverable || outcome is { Kind: LiteKind.Refused, NothingSent: true })
            {
                try { if (replies!.NotSent(marker)) { correlation = null; } }
                catch (Exception) { }
            }
            else if (outcome.Kind == LiteKind.Refused) { name = "unconfirmed"; }
        }
        AppendTerminal(name);
        // An older host ignores expectsReply and cannot tell its refusals apart, so the CLI reads any expects-reply refusal
        // as unconfirmed unless this host vouches that nothing left it. A sender custody refusal (#6399) is vouched on every send.
        // So is a long send's refusal before its blob could be fetched (u69 PR2b), which only this host can know.
        bool? nothingSent = outcome is { Kind: LiteKind.Refused, NothingSent: true } && (expects || LiteSenderOutbox.IsRefusal(outcome.Code)
            || longText is not null && outcome.Code is AgentLiteSender.BlobUnavailable or LiteReceiver.BlobMalformed or AgentLiteSender.UpgradeRequired or AgentLiteSender.LongTextChanged) ? true : null;
        return new LiteSendReply(name, outcome.Code, outcome.Request, correlation, outcome.Attention, nothingSent,
            outcome.Kind == LiteKind.Delivered ? outcome.At?.ToUniversalTime() : null, outcome.ReplyTo, outcome.Kind == LiteKind.Pending ? outcome.RetryAfter : null);

        void AppendTerminal(string terminal)
        {
            bool terminalWritten;
            try { terminalWritten = appendAttempt?.Invoke(attempt with { Outcome = terminal }, text) == true; }
            catch (Exception) { throw TerminalAuditUnavailable(); }
            if (!terminalWritten) { throw TerminalAuditUnavailable(); }
        }
    }

    static InvalidOperationException AuditUnavailable() =>
        new("refused: auditUnwritable: the agent audit log could not be written; nothing was sent");

    // u69 PR2b: longText names a raw text file the CLI saved in this host's long-messages folder for a session on another machine.
    // It is believed only if hashing the routed target and the file gives its name, so a caller cannot send a file it did not save
    // for this target; the decoded length must be the length given, under the same character rules as text.
    static async Task<(LiteLongText, string)> CheckLongTextAsync(JsonElement value, string machine, string session, string? folder, CancellationToken ct)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String || n.GetString() is not { } name
            || !LongNamePattern().IsMatch(name) || !value.TryGetProperty("chars", out var c) || c.ValueKind != JsonValueKind.Number || !c.TryGetInt32(out var chars)
            || chars is <= MaxText or > LongMessages.MaxChars)
        { throw new ArgumentException($"refused: badRequest: longText needs a name of 32 lowercase hex digits and chars over {MaxText}, at most {LongMessages.MaxChars}; nothing was sent"); }
        if (folder is null) { throw new InvalidOperationException("refused: longTextUnavailable: this host cannot send long text; nothing was sent"); }
        static ArgumentException Bad(string why) => new($"refused: badLongText: {why}; nothing was sent");
        string path;
        FileStream file;
        try
        {
            path = Path.Combine(PrivateFolder.Ensure(folder, "the long-messages folder", "nothing is sent"), name + ".txt");
            if (!File.Exists(path)) { throw Bad("no saved text has that name"); }
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) { throw Bad("the saved text is a link"); }
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Bad("the saved text cannot be read"); }
        await using (file)
        {
            if (file.Length > LongMessages.MaxBytes) { throw Bad($"the saved text is over {LongMessages.MaxBytes} bytes"); }
            using var named = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            named.AppendData(Encoding.UTF8.GetBytes(machine + "/" + session + "\n"));
            var decoder = new UTF8Encoding(false, true).GetDecoder();
            var bytes = new byte[64 * 1024];
            var decoded = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            long total = 0, count = 0;
            var blank = true;
            try
            {
                int read;
                do
                {
                    read = await file.ReadAsync(bytes, ct);
                    total += read;
                    if (total > LongMessages.MaxBytes) { throw Bad($"the saved text is over {LongMessages.MaxBytes} bytes"); }
                    named.AppendData(bytes, 0, read);
                    whole.AppendData(bytes, 0, read);
                    var got = decoder.GetChars(bytes, 0, read, decoded, 0, flush: read == 0);
                    count += got;
                    for (var i = 0; i < got; i++)
                    {
                        if (char.IsControl(decoded[i]) && decoded[i] is not ('\n' or '\r' or '\t')) { throw Bad("the saved text holds control characters other than tab, CR and LF"); }
                        blank &= char.IsWhiteSpace(decoded[i]);
                    }
                } while (read > 0);
            }
            catch (DecoderFallbackException) { throw Bad("the saved text is not UTF-8"); }
            catch (IOException) { throw Bad("the saved text cannot be read"); }
            if (!string.Equals(Convert.ToHexStringLower(named.GetHashAndReset())[..32], name, StringComparison.Ordinal)) { throw Bad("the saved text is not the text saved for this target"); }
            if (count != chars) { throw Bad("the saved text is not the length given"); }
            if (blank) { throw Bad("the saved text is blank"); }
            var sha = whole.GetHashAndReset();
            return (new LiteLongText(path, total, Codec.Base64Url(sha), chars), Convert.ToHexStringLower(sha));
        }
    }

    static InvalidOperationException TerminalAuditUnavailable() =>
        new("refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent");

    [GeneratedRegex(@"^agent_bridge_[0-9a-f]{16}\z")]
    private static partial Regex SessionPattern();

    // Agent attachments (S1, LiteAttachments): full paths of files on this machine, read by the host when it sends. Absent or null is none.
    static IReadOnlyList<string> Files(JsonElement data)
    {
        if (!data.TryGetProperty("attachments", out var list) || list.ValueKind == JsonValueKind.Null) { return []; }
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > AttachmentLimits.PerReply
            || list.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String || p.GetString() is not { Length: > 0 } path || !Path.IsPathFullyQualified(path)))
        { throw new ArgumentException($"refused: badAttachments: attachments are at most {AttachmentLimits.PerReply} full paths to files; nothing was sent"); }
        return [.. list.EnumerateArray().Select(p => p.GetString()!)];
    }

    [GeneratedRegex(@"^[0-9a-f]{32}\z")]
    private static partial Regex LongNamePattern();

    static string? Field(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
// An unwired sender reports off; the host never falls back to another transport or target.
public sealed class LiteOffSender : ILiteSender
{
    public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct) =>
        Task.FromResult(new LiteOutcome(LiteKind.Off, null, AgentLiteSender.ValidRequest(input.Request) ? input.Request! : ""));
}
