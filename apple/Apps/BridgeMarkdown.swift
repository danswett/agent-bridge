import AgentBridgeAppleCore
import SwiftUI

/// Markdown is rendered as native text. Images and raw HTML never fetch or execute.
struct BridgeMarkdown: View {
    private let source: String

    init(_ source: String) {
        self.source = source
    }

    var body: some View {
        MarkdownDocumentView(source: source).equatable()
        #if os(macOS)
            .font(.system(size: 15))
        #endif
            .lineSpacing(4)
    }
}

private struct MarkdownDocumentView: View, Equatable {
    let source: String

    nonisolated static func == (lhs: Self, rhs: Self) -> Bool {
        // Canonically equivalent strings can contain different link URL bytes.
        lhs.source.utf8.elementsEqual(rhs.source.utf8)
    }

    var body: some View {
        // Parsing in a View initializer repeats on unrelated parent updates.
        // Unchanged input can now skip parsing during parent updates.
        let document = BridgeMarkdownDocument(source)
        VStack(alignment: .leading, spacing: 14) {
            ForEach(document.blocks) { MarkdownBlockView(block: $0) }
            if document.isTruncated {
                Text("Additional content was shortened for display.").font(.caption).foregroundStyle(.secondary)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

private struct MarkdownBlockView: View {
    let block: BridgeMarkdownDocument.Block

    var body: some View {
        switch block.kind {
        case let .paragraph(text):
            Text(markdownInline(text))
        case let .heading(level, text):
            Text(markdownInline(text))
                .font(level == 1 ? .title2 : level == 2 ? .title3 : .headline).fontWeight(.semibold)
                .accessibilityAddTraits(.isHeader)
        case let .code(text):
            ScrollView(.horizontal) { Text(verbatim: text).font(.body.monospaced()).padding(14) }
                .background(.primary.opacity(0.05), in: .rect(cornerRadius: 12))
        case let .quote(blocks):
            HStack(alignment: .top, spacing: 10) {
                RoundedRectangle(cornerRadius: 2).fill(.tertiary).frame(width: 3)
                VStack(alignment: .leading, spacing: 8) {
                    ForEach(blocks) { MarkdownBlockView(block: $0) }
                }
            }
            .fixedSize(horizontal: false, vertical: true)
            .foregroundStyle(.secondary)
        case let .list(ordered, start, items):
            VStack(alignment: .leading, spacing: 8) {
                ForEach(Array(items.enumerated()), id: \.element.id) { index, item in
                    HStack(alignment: .firstTextBaseline, spacing: 8) {
                        Text(ordered ? "\(start + index)." : "•").monospacedDigit().frame(minWidth: 20, alignment: .trailing)
                        VStack(alignment: .leading, spacing: 8) {
                            ForEach(item.blocks) { MarkdownBlockView(block: $0) }
                        }
                    }
                }
            }
        case .rule:
            Divider().accessibilityLabel("Separator")
        case let .table(headers, rows):
            ScrollView(.horizontal) {
                Grid(alignment: .topLeading, horizontalSpacing: 16, verticalSpacing: 11) {
                    GridRow {
                        ForEach(headers.indices, id: \.self) { index in
                            cell(headers[index], columns: headers.count).fontWeight(.semibold).accessibilityAddTraits(.isHeader)
                        }
                    }
                    Divider().gridCellUnsizedAxes(.horizontal)
                    ForEach(rows.indices, id: \.self) { row in
                        GridRow {
                            ForEach(headers.indices, id: \.self) { column in cell(rows[row][column], columns: headers.count) }
                        }
                        if row != rows.indices.last {
                            Divider().opacity(0.5).gridCellUnsizedAxes(.horizontal)
                        }
                    }
                }
                .font(.callout)
                .padding(.vertical, 4)
            }
        }
    }

    private func cell(_ text: String, columns: Int) -> some View {
        Text(markdownInline(text))
            .fixedSize(horizontal: false, vertical: true)
            .containerRelativeFrame(.horizontal, alignment: .leading) { width, _ in
                // Share the available width until the columns need horizontal scrolling.
                max(136, (width - CGFloat(columns - 1) * 16) / CGFloat(columns))
            }
    }
}

private func markdownInline(_ text: String) -> AttributedString {
    var value = (try? AttributedString(markdown: text, options: .init(interpretedSyntax: .inlineOnlyPreservingWhitespace))) ?? AttributedString(text)
    // A host may supply text, but it cannot turn a file or script URL into a native action.
    for run in value.runs {
        if let link = run.link, !["https", "http", "mailto"].contains(link.scheme?.lowercased() ?? "") {
            value[run.range].link = nil
        }
    }
    return value
}
