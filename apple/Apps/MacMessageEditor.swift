#if os(macOS)
    import SwiftUI

    /// Handle keys inside the field editor. The outer SwiftUI key handler can
    /// miss Return once AppKit owns the insertion point.
    struct MacMessageEditor: NSViewRepresentable {
        @Binding var text: String
        @Binding var focused: Bool
        let enabled: Bool
        let placeholder: String
        let focusRequest: UUID
        let cursor: Cursor
        let submit: () -> Void
        var pasteImage: (() -> Void)?

        @MainActor final class Cursor {
            weak var editor: Editor?
            var restore: NSRange?
        }

        final class Editor: NSTextView {
            var submit: (() -> Void)?
            var pasteImage: (() -> Void)?

            override func keyDown(with event: NSEvent) {
                let modifiers = event.modifierFlags.intersection([.shift, .option, .command, .control])
                guard isEditable, !hasMarkedText(), event.keyCode == 36 || event.keyCode == 76,
                      modifiers.isEmpty || modifiers == .shift || modifiers == .command
                else {
                    super.keyDown(with: event)
                    return
                }
                if modifiers == .shift {
                    insertNewline(nil)
                } else if !event.isARepeat {
                    submit?()
                }
            }

            override func paste(_ sender: Any?) {
                if isEditable, let pasteImage,
                   NSPasteboard.general.availableType(from: [.png, .init("public.jpeg"), .tiff]) != nil,
                   NSPasteboard.general.availableType(from: [.string, .fileURL]) == nil
                {
                    pasteImage()
                } else {
                    super.paste(sender)
                }
            }
        }

        final class Coordinator: NSObject, NSTextViewDelegate {
            var owner: MacMessageEditor
            init(_ owner: MacMessageEditor) { self.owner = owner }
            func textDidChange(_ notification: Notification) {
                guard let view = notification.object as? Editor else { return }
                owner.text = view.string
            }

            func textDidBeginEditing(_: Notification) { owner.focused = true }
            func textDidEndEditing(_: Notification) { owner.focused = false }
        }

        func makeCoordinator() -> Coordinator { Coordinator(self) }

        func makeNSView(context: Context) -> NSScrollView {
            let scroll = NSScrollView()
            scroll.drawsBackground = false
            scroll.hasVerticalScroller = true
            scroll.autohidesScrollers = true
            let editor = Editor(frame: NSRect(x: 0, y: 0, width: 100, height: 38))
            editor.minSize = NSSize(width: 0, height: 38)
            editor.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
            editor.drawsBackground = false
            editor.isRichText = false
            editor.importsGraphics = false
            editor.allowsUndo = true
            editor.isAutomaticQuoteSubstitutionEnabled = false
            editor.isAutomaticDashSubstitutionEnabled = false
            editor.isAutomaticTextReplacementEnabled = false
            editor.font = .systemFont(ofSize: 15)
            editor.textContainerInset = .zero
            editor.isVerticallyResizable = true
            editor.isHorizontallyResizable = false
            editor.autoresizingMask = [.width]
            editor.textContainer?.widthTracksTextView = true
            editor.delegate = context.coordinator
            editor.setAccessibilityIdentifier("conversation.input")
            editor.setAccessibilityLabel("Message")
            cursor.editor = editor
            scroll.documentView = editor
            return scroll
        }

        func updateNSView(_ scroll: NSScrollView, context: Context) {
            guard let editor = scroll.documentView as? Editor else { return }
            let request = context.coordinator.owner.focusRequest != focusRequest
            context.coordinator.owner = self
            editor.submit = submit
            editor.pasteImage = pasteImage
            if editor.isEditable != enabled { editor.isEditable = enabled }
            editor.setAccessibilityHelp(placeholder)
            if !editor.hasMarkedText(), !editor.string.utf8.elementsEqual(text.utf8) {
                editor.string = text
                editor.setSelectedRange(NSRange(location: text.utf16.count, length: 0))
                editor.scrollRangeToVisible(editor.selectedRange())
            }
            if let caret = cursor.restore, enabled, NSMaxRange(caret) <= editor.string.utf16.count {
                cursor.restore = nil
                editor.window?.makeFirstResponder(editor)
                editor.setSelectedRange(caret)
                editor.scrollRangeToVisible(caret)
            } else if request, enabled {
                editor.window?.makeFirstResponder(editor)
            }
        }

        func sizeThatFits(_ proposal: ProposedViewSize, nsView _: NSScrollView, context _: Context) -> CGSize? {
            guard let width = proposal.width, width > 10, width.isFinite else { return nil }
            let font = NSFont.systemFont(ofSize: 15)
            let height = (text + "\u{200B}" as NSString).boundingRect(
                with: NSSize(width: width - 10, height: .greatestFiniteMagnitude),
                options: [.usesLineFragmentOrigin, .usesFontLeading], attributes: [.font: font]
            ).height
            return CGSize(width: width, height: min(max(38, ceil(height) + 2), 150))
        }
    }
#endif
