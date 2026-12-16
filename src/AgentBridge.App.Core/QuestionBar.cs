namespace AgentBridge.App.Core;

// The "Question waiting" bar above the reply box (#1657): it shows while a question is open and its
// card is wholly out of the conversation's view, so the person never has to hunt for it. The card
// itself sits in the conversation where it was asked and is never pinned over it.
public static class QuestionBar
{
    // top is the card's offset from the top of the viewport (negative once scrolled past). barSpace is the room the
    // bar itself takes from the viewport now (0 while hidden): whether there is a conversation to look at is judged
    // with it given back. At a window too short for both, the bar shown took the last of the viewport, which hid it
    // again, and that gave the viewport back: a layout cycle every pass (#7529). Showing the bar otherwise only moves
    // the card further out of view, so the bar it shows stays.
    public static bool Shows(bool asked, bool viewingConversation, double top, double height, double viewport, double barSpace = 0)
        => asked && viewingConversation && viewport + barSpace > 0 && (top + height <= 0 || top >= viewport);
}
