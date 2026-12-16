import XCTest

@MainActor
final class ComposerTests: XCTestCase {
    func testEmptyWorkbenchKeepsComposerVisibleBeforeAndAfterMultilineTyping() {
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launchArguments = ["--ui-fixture", "--preview-empty", "--compact-workbench", "--simulated-dictation"]
        app.launch()
        let window = app.windows.containing(.any, identifier: "conversation.input").firstMatch
        let input = app.descendants(matching: .any)["conversation.input"]
        let microphone = app.buttons["conversation.dictate"]
        let send = app.buttons["conversation.send"]
        XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))

        func checkLayout() {
            let bounds = window.frame
            for control in [input, microphone, send] {
                XCTAssertTrue(control.exists)
                let frame = control.frame
                XCTAssertFalse(frame.isEmpty)
                XCTAssertTrue(bounds.contains(frame), "\(control.identifier) at \(frame) exceeds \(bounds)")
                XCTAssertGreaterThanOrEqual(bounds.maxY - frame.maxY, 20, control.identifier)
            }
            XCTAssertLessThanOrEqual(microphone.frame.maxX, send.frame.minX)
        }

        checkLayout()
        input.click()
        input.typeText("First line")
        input.typeKey(.return, modifierFlags: .shift)
        input.typeText("Second line")
        input.typeKey(.return, modifierFlags: .shift)
        input.typeText("Third line")
        XCTAssertEqual(input.value as? String, "First line\nSecond line\nThird line")
        checkLayout()

        input.typeKey("a", modifierFlags: .command)
        microphone.click()
        let stop = app.buttons["conversation.dictation.stop"]
        XCTAssertTrue(stop.wait(for: \.isHittable, toEqual: true, timeout: 8))
        XCTAssertTrue(window.frame.contains(stop.frame))
        stop.click()
        XCTAssertEqual(input.value as? String, "Check the draft")
        XCTAssertFalse(send.isEnabled)
        checkLayout()
    }

    func testSessionContextMenuRenamesTheSelectedChatAndRestoresItsOriginalTitle() {
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launchArguments = ["--ui-fixture", "--preview-chat"]
        app.launch()
        let row = app.descendants(matching: .any).matching(identifier: "session.preview:preview-build").firstMatch
        let field = app.textFields["session.name"]
        let save = app.buttons["session.rename.save"]
        let reset = app.buttons["session.rename.reset"]
        let original = "Build protocol compatibility tests"
        let alias = "Release checks"

        func openEditor(expected: String) {
            XCTAssertTrue(row.wait(for: \.isHittable, toEqual: true, timeout: 15))
            row.rightClick()
            let rename = app.menuItems["Rename…"]
            XCTAssertTrue(rename.wait(for: \.isHittable, toEqual: true, timeout: 8))
            rename.click()
            XCTAssertTrue(field.wait(for: \.isHittable, toEqual: true, timeout: 8))
            XCTAssertEqual(field.value as? String, expected)
            XCTAssertFalse(save.isEnabled)
        }

        func replaceName(_ newName: String) {
            field.click()
            field.typeKey("a", modifierFlags: .command)
            field.typeText(newName)
            XCTAssertTrue(save.wait(for: \.isEnabled, toEqual: true, timeout: 8))
        }

        openEditor(expected: original)
        XCTAssertFalse(reset.exists)
        replaceName("Discard this")
        app.buttons["session.rename.cancel"].click()
        XCTAssertTrue(field.waitForNonExistence(timeout: 8))

        openEditor(expected: original)
        replaceName(alias)
        save.click()
        XCTAssertTrue(field.waitForNonExistence(timeout: 8))
        XCTAssertTrue(app.windows.firstMatch.wait(for: \.title, toEqual: alias, timeout: 8))

        openEditor(expected: alias)
        reset.click()
        XCTAssertTrue(field.waitForNonExistence(timeout: 8))
        XCTAssertTrue(app.windows.firstMatch.wait(for: \.title, toEqual: original, timeout: 8))
    }

    func testStoppingSimulatedDictationEditsTheDraftAndWaitsForExplicitSend() {
        continueAfterFailure = false
        let app = XCUIApplication()
        app.launchArguments = ["--ui-fixture", "--preview-chat", "--simulated-dictation"]
        app.launch()
        let input = app.descendants(matching: .any)["conversation.input"]
        let send = app.buttons["conversation.send"]
        let stop = app.buttons["conversation.dictation.stop"]
        let receipt = app.staticTexts["Simulated delivery"]
        XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))
        input.click()
        input.typeText("Review.")
        XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))
        app.buttons["conversation.dictate"].click()
        XCTAssertTrue(stop.wait(for: \.isHittable, toEqual: true, timeout: 8))
        XCTAssertTrue(send.exists)
        XCTAssertFalse(send.isEnabled)
        XCTAssertEqual(input.value as? String, "Review.")
        XCTAssertFalse(receipt.exists)
        stop.click()
        XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))
        let draft = input.value as? String
        XCTAssertTrue(draft?.hasPrefix("Review.") == true)
        XCTAssertTrue(draft?.contains("Check the draft") == true)
        XCTAssertFalse(receipt.exists)
        send.click()
        XCTAssertTrue(receipt.waitForExistence(timeout: 8))
        XCTAssertFalse(send.isEnabled)
    }
}
