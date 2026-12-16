import SwiftUI

enum AppAppearance: String, CaseIterable, Identifiable {
    case system, light, dark

    static let preference = "bridge.appearance"
    var id: String { rawValue }

    static func saved(_ value: String) -> Self {
        Self(rawValue: value) ?? .system
    }

    var scheme: ColorScheme? {
        switch self {
        case .system: nil
        case .light: .light
        case .dark: .dark
        }
    }
}
