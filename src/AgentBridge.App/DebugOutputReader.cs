using AgentBridge.App.Core;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace AgentBridge.App;

// Reads OutputDebugString output the way DebugView does: a writer waits (up to 10 s) for BUFFER_READY, writes its process
// id and text to the shared buffer, and sets DATA_READY. The reader must answer promptly, so it only copies the text out.
sealed class DebugOutputReader : IDisposable, LayoutCycleCaptureSession.IReader
{
    const int BufferSize = 4096;
    readonly EventWaitHandle bufferReady;
    readonly EventWaitHandle dataReady;
    readonly MemoryMappedFile buffer;
    readonly MemoryMappedViewAccessor view;
    readonly ManualResetEvent stop = new(false);
    readonly Thread thread;
    readonly int processId;
    readonly Action<string> received;
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Stopped => stopped.Task;
    bool stopping;

    DebugOutputReader(EventWaitHandle bufferReady, EventWaitHandle dataReady, MemoryMappedFile buffer, int processId, Action<string> received)
    {
        this.bufferReady = bufferReady;
        this.dataReady = dataReady;
        this.buffer = buffer;
        this.processId = processId;
        this.received = received;
        view = buffer.CreateViewAccessor(0, BufferSize, MemoryMappedFileAccess.Read);
        thread = new Thread(Run) { IsBackground = true, Name = "layout cycle trace reader" };
        thread.Start();
    }

    // Null, with why, when another reader already owns the session's debug output.
    internal static DebugOutputReader? TryStart(int processId, Action<string> received, out string? why, string names = "DBWIN")
    {
        EventWaitHandle? ready = null, data = null;
        MemoryMappedFile? shared = null;
        try
        {
            ready = new EventWaitHandle(false, EventResetMode.AutoReset, $"{names}_BUFFER_READY", out var newReady);
            data = new EventWaitHandle(false, EventResetMode.AutoReset, $"{names}_DATA_READY", out var newData);
            if (!newReady || !newData) { throw new IOException("another debug output reader is running"); }
            shared = MemoryMappedFile.CreateNew($"{names}_BUFFER", BufferSize);
            why = null;
            return new DebugOutputReader(ready, data, shared, processId, received);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            ready?.Dispose();
            data?.Dispose();
            shared?.Dispose();
            why = error.Message;
            return null;
        }
    }

    void Run()
    {
        var text = new byte[BufferSize - sizeof(int)];
        WaitHandle[] waits = [dataReady, stop];
        try
        {
            bufferReady.Set();
            while (WaitHandle.WaitAny(waits) == 0)
            {
                if (view.ReadInt32(0) == processId)
                {
                    view.ReadArray(sizeof(int), text, 0, text.Length);
                    var length = Array.IndexOf(text, (byte)0);
                    try { received(Encoding.Latin1.GetString(text, 0, length < 0 ? text.Length : length)); }
                    catch (Exception) { }
                }
                bufferReady.Set();
            }
        }
        catch (Exception) { }
        finally
        {
            // Only this thread uses the handles, so it closes them as it ends; nothing waits for it.
            // A writer that opened the events before they close may be waiting: let it go now rather than in 10 s.
            try { bufferReady.Set(); } catch (Exception) { }
            view.Dispose();
            buffer.Dispose();
            dataReady.Dispose();
            bufferReady.Dispose();
            lock (stop) { stopping = true; stop.Dispose(); }
            stopped.TrySetResult();
        }
    }

    public void Stop() => Dispose();

    // Asks the reader's thread to end and returns at once (it may be busy handing on a line); Stopped completes as it ends.
    public void Dispose()
    {
        lock (stop)
        {
            if (stopping) { return; }
            stopping = true;
            stop.Set();
        }
    }
}