using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.Local;

// A session's instance id (agent-principals.md, the principal's `instance` field): which process the session runs in now.
// base64url(SHA-256(F("agent-bridge session instance v1", machine, session, pid, processStartUtc))[0..12]), where F is
// #391 section 3.2's framing: each field as a 4-byte big-endian length, then its UTF-8 bytes. The pid and the process start
// (UTC ticks) are written in invariant decimal. Stable across host restarts (nothing in it belongs to the host) and new
// for each process, so a switch's health gate can tell a re-adopted session from a restarted one.
public static class SessionInstance
{
    const string Label = "agent-bridge session instance v1";

    public static string Id(string machine, string session, int pid, long processStartUtcTicks)
    {
        ArgumentException.ThrowIfNullOrEmpty(machine);
        ArgumentException.ThrowIfNullOrEmpty(session);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pid, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(processStartUtcTicks, 0);
        using var framed = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var field in new[] { Label, machine, session, pid.ToString(CultureInfo.InvariantCulture), processStartUtcTicks.ToString(CultureInfo.InvariantCulture) })
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            framed.Write(length);
            framed.Write(bytes);
        }
        return Convert.ToBase64String(SHA256.HashData(framed.ToArray()), 0, 12).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
