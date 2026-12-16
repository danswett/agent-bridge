import SwiftUI

struct TranscriptStyle {
    enum Face: String, CaseIterable {
        case system, rounded, serif

        var design: Font.Design {
            switch self {
            case .system: .default
            case .rounded: .rounded
            case .serif: .serif
            }
        }
    }

    static let faceKey = "bridge.reading.typeface"
    static let spacingKey = "bridge.reading.extraSpacing"
    let face: Face
    let lineSpacing: CGFloat

    init(savedFace: String, extraSpacing: Bool) {
        face = Face(rawValue: savedFace) ?? .system
        lineSpacing = extraSpacing ? 8 : 4
    }

    var prose: Font {
        #if os(macOS)
            .system(size: 15, design: face.design)
        #else
            .system(.body, design: face.design)
        #endif
    }
}
