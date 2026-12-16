import Foundation

enum ComposerControls {
    #if os(iOS)
        static let attachmentTarget: CGFloat = 44
    #else
        static let attachmentTarget: CGFloat = 32
    #endif

    static func usesGlass(reduceTransparency: Bool, increasedContrast: Bool) -> Bool {
        !reduceTransparency && !increasedContrast
    }
}
