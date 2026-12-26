using System.Runtime.InteropServices;

namespace AgentBridge.Host.Delivery.Windows;

[StructLayout(LayoutKind.Explicit, Size = 20)]
internal struct ConsoleKeyRecord
{
    [FieldOffset(0)] public ushort EventType;
    [FieldOffset(4)] public int KeyDown;
    [FieldOffset(8)] public ushort RepeatCount;
    [FieldOffset(10)] public ushort VirtualKeyCode;
    [FieldOffset(12)] public ushort VirtualScanCode;
    [FieldOffset(14)] public char UnicodeChar;
    [FieldOffset(16)] public uint ControlKeyState;
}

internal static class ConsoleKeyInput
{
    public static ConsoleKeyRecord[] Text(string text)
    {
        var records = new ConsoleKeyRecord[text.Length * 2];
        for (var i = 0; i < text.Length; i++)
        {
            // Ctrl+E and Ctrl+U (the line-clear keys the host itself sends; typed words are collapsed and never carry a control character)
            // go as real key events, the virtual key and Ctrl held, as Ctrl+Q does: Codex ignores a control character sent as a
            // character (docs/host-replies.md), and Copilot and Claude read the same character either way (#8354 review).
            records[2 * i] = text[i] switch
            {
                '\r' => Key('\r', 13, 1),
                '\u0005' => Key('\u0005', 0x45, 1, LeftCtrl),
                '\u0015' => Key('\u0015', 0x55, 1, LeftCtrl),
                var c => Key(c, 0, 1),
            };
            records[2 * i + 1] = records[2 * i];
            records[2 * i + 1].KeyDown = 0;
        }
        return records;
    }

    public static ConsoleKeyRecord[] Submit(SubmitKey key) => key switch
    {
        SubmitKey.None => [],
        SubmitKey.Enter => Text("\r"),
        SubmitKey.Queue => [Key('\u0011', 0x51, 1, LeftCtrl), Key('\u0011', 0x51, 0, LeftCtrl)],
        SubmitKey.Tab => [Key('\t', 0x09, 1), Key('\t', 0x09, 0)],
        // Codex's composer edits only on real keys: Ctrl+E (end of line) then Ctrl+U (delete to line start) take its words out.
        SubmitKey.Clear => [Key('\u0005', 0x45, 1, 8), Key('\u0005', 0x45, 0, 8), Key('\u0015', 0x55, 1, 8), Key('\u0015', 0x55, 0, 8)],
        _ => throw new ArgumentException("Unknown submit key; no keys are sent.", nameof(key)),
    };

    const uint LeftCtrl = 8;

    static ConsoleKeyRecord Key(char character, ushort virtualKey, int down, uint control = 0) =>
        new() { EventType = 1, KeyDown = down, RepeatCount = 1, VirtualKeyCode = virtualKey,
            UnicodeChar = character, ControlKeyState = control };
}
