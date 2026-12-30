namespace AgentBridge.Quality.Tests;

/// <summary>The binary download's bounds, against stand-in child streams: no process is started.</summary>
public sealed class CiClusterDownloadTests
{
    /// <summary>A stand-in child stream of <paramref name="length"/> bytes; it can wait for another stream's end first, or block at its own end until released.</summary>
    sealed class Feed(long length, ManualResetEventSlim? after = null, bool block = false) : Stream
    {
        long left = length;
        public ManualResetEventSlim Ended { get; } = new();
        readonly ManualResetEventSlim released = new();
        public void Release() => released.Set();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (after is not null && !after.Wait(TimeSpan.FromSeconds(10))) return 0;
            if (left == 0) { Ended.Set(); if (block) released.Wait(TimeSpan.FromSeconds(10)); return 0; }
            var n = (int)Math.Min(count, left);
            Array.Fill(buffer, (byte)'x', offset, n);
            left -= n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void A_childs_stderr_is_drained_alongside_stdout_and_kept_bounded()
    {
        // stdout gives nothing until stderr's 10 MB have been read, so reading them one after the other would stall.
        var stderr = new Feed(10 << 20);
        Assert.Equal(1000, CiClusterTrx.Drain(new Feed(1000, stderr.Ended), stderr, TimeSpan.FromSeconds(20), () => { }, () => 0, "p").Length);
        var failed = Assert.Throws<InvalidOperationException>(() =>
            CiClusterTrx.Drain(new Feed(10), new Feed(10 << 20), TimeSpan.FromSeconds(20), () => { }, () => 1, "p"));
        Assert.StartsWith("gh api p failed (1): xxxx", failed.Message, StringComparison.Ordinal);
        Assert.True(failed.Message.Length < 250);
    }

    [Fact]
    public void A_stalled_or_oversized_child_is_killed()
    {
        var stalled = new Feed(0, block: true);
        var killed = 0;
        Assert.Throws<TimeoutException>(() => CiClusterTrx.Drain(stalled, new Feed(0), TimeSpan.FromMilliseconds(200),
            () => { killed++; stalled.Release(); }, () => 0, "p"));
        Assert.Equal(1, killed);
        Assert.Throws<InvalidDataException>(() => CiClusterTrx.Drain(new Feed(CiClusterTrx.MaxArtifactBytes + (1 << 20)), new Feed(0),
            TimeSpan.FromSeconds(20), () => killed++, () => 0, "p"));
        Assert.Equal(2, killed);
        // Both streams closed but the child never exits: still stopped at the bound.
        var exit = new ManualResetEventSlim();
        Assert.Throws<TimeoutException>(() => CiClusterTrx.Drain(new Feed(10), new Feed(0), TimeSpan.FromMilliseconds(200),
            () => { killed++; exit.Set(); }, () => { exit.Wait(TimeSpan.FromSeconds(10)); return 0; }, "p"));
        Assert.Equal(3, killed);
    }
}
