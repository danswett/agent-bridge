import Foundation

public enum SessionTitle {
    /// Match DisplayTitles.Valid and Invisible.Is. Only an ordinary space is
    /// permitted between visible scalars, including when the host sends an override.
    private static func valid(_ value: String) -> Bool {
        guard (1 ... 120).contains(value.utf16.count) else { return false }
        var visible = false
        for scalar in value.unicodeScalars where scalar != " " {
            let properties = scalar.properties
            guard !properties.isWhitespace, !properties.isDefaultIgnorableCodePoint, scalar.value != 0x2800 else { return false }
            switch properties.generalCategory {
            case .control, .format, .unassigned, .nonspacingMark, .spacingMark, .enclosingMark:
                return false
            default:
                visible = true
            }
        }
        return visible
    }

    static func read(_ value: JSONValue?) -> String? {
        guard let title = value?.string, valid(title) else { return nil }
        return title
    }

    public static func normalized(_ text: String) throws -> String {
        // The host accepts whitespace alone as a reset. Otherwise it validates
        // the raw input first, so trimming cannot hide a control or an overlong name.
        if text.unicodeScalars.allSatisfy(\.properties.isWhitespace) { return "" }
        guard valid(text) else {
            throw BridgeOperationError("Use up to 120 plain-text characters without controls or invisible characters, or leave the name blank to clear it.")
        }
        return text.trimmingCharacters(in: .whitespaces)
    }

    public static func validateReceipt(_ result: JSONValue, sessionID: String, title: String) throws {
        let failure = BridgeOperationError("The machine did not confirm the requested session name. Check the session before trying again.")
        guard !sessionID.isEmpty, let id = result["id"]?.string, id.utf8.elementsEqual(sessionID.utf8),
              let saved = result["displayTitle"] else { throw failure }
        if title.isEmpty {
            guard saved == .null else { throw failure }
        } else {
            guard let value = read(saved), value.utf8.elementsEqual(title.utf8) else { throw failure }
        }
    }
}
