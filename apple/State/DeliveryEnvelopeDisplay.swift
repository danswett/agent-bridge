import Foundation

/// Presentation only. A pasted header cannot establish authorship or delivery.
enum DeliveryEnvelopeDisplay {
    private static let header = try? NSRegularExpression(
        pattern: #"(?<open>[\[(])ab:from=(?<sender>system|(?:owner|agent):[A-Za-z0-9%._~-]+(?: \([A-Za-z0-9 ._-]{1,48}\))?)\|id=(?<id>[A-Za-z0-9_.-]+)\|seq=[uq][1-9][0-9]*\|at=(?<time>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}[+-][0-9]{2}:[0-9]{2})\|pri=(?:urgent|normal|fyi)\|n=(?<count>[0-9]+)\](?<space> ?)"#
    )

    static func text(_ raw: String) -> String {
        guard raw.contains("ab:from="), let header else { return raw }
        let source = raw as NSString
        var shown = ""
        var cursor = 0
        for match in header.matches(in: raw, range: NSRange(location: 0, length: source.length)) {
            shown += source.substring(with: NSRange(location: cursor, length: match.range.location - cursor))
            while shown.unicodeScalars.last?.properties.isWhitespace == true { shown.unicodeScalars.removeLast() }
            if !shown.isEmpty { shown += "\n\n" }
            cursor = NSMaxRange(match.range)
        }
        guard cursor > 0 else { return raw }
        shown += source.substring(from: cursor)
        return shown.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// A batch may be separated by blank lines or flattened to spaces by
    /// the terminal. Only an exact UTF-16 body can introduce an inline header.
    static func ownerMessages(_ raw: String) -> [UUID: String] {
        guard raw.contains("[ab:from=owner:"), let header else { return [:] }
        let clock = DateFormatter()
        clock.locale = Locale(identifier: "en_US_POSIX")
        clock.dateFormat = "yyyy-MM-dd'T'HH:mm:ssXXX"
        var messages: [UUID: String] = [:]
        var seen = Set<UUID>()
        for paragraph in raw.components(separatedBy: "\n\n") {
            let line = paragraph as NSString
            var remaining = NSRange(location: 0, length: line.length)
            while remaining.length > 0, let match = header.firstMatch(in: paragraph, options: .anchored, range: remaining) {
                func field(_ name: String) -> String { line.substring(with: match.range(withName: name)) }
                let start = NSMaxRange(match.range)
                guard field("open") == "[", field("space") == " ", clock.date(from: field("time")) != nil,
                      let length = Int(field("count")), length > 0, length <= line.length - start else { break }
                let end = start + length
                var next = end
                while next < line.length, line.character(at: next) == 32 { next += 1 }
                remaining = NSRange(location: next, length: line.length - next)
                guard end == line.length || (next > end && line.range(of: "[ab:from=", options: .anchored, range: remaining).location == next) else { break }
                let body = line.substring(with: NSRange(location: start, length: length))
                guard !body.contains("[ab:") else { break }
                if field("sender").hasPrefix("owner:"), let id = UUID(uuidString: field("id")) {
                    // Two matches for one request are ambiguous.
                    messages[id] = seen.insert(id).inserted ? body : nil
                }
            }
        }
        return messages
    }

    static func normalized(_ raw: String) -> String {
        var words = ""
        var space = false
        for scalar in raw.precomposedStringWithCompatibilityMapping.unicodeScalars {
            if scalar.properties.isWhitespace {
                space = !words.isEmpty
            } else if scalar.properties.generalCategory != .format, scalar.properties.generalCategory != .control {
                if space { words.append(" ") }
                words.unicodeScalars.append(scalar)
                space = false
            }
        }
        // Removing format characters can bring previously separated marks together.
        return words.precomposedStringWithCompatibilityMapping
            .replacingOccurrences(of: #"(?i)\[(?=ab:)"#, with: "(", options: .regularExpression)
    }
}
