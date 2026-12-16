#if targetEnvironment(simulator)
    import XCTest

    @MainActor
    final class SessionGlanceTests: XCTestCase {
        func testAppearanceChangesPersistWhenReopeningConnectionSettings() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture"]
            app.launch()
            XCTAssertTrue(app.buttons["Start Live Activity"].waitForExistence(timeout: 15))
            let settings = app.descendants(matching: .any)["connection.open"].firstMatch
            if !settings.exists || !settings.isHittable { app.navigationBars.buttons["Sessions"].tap() }

            func openAppearance() {
                XCTAssertTrue(settings.waitForExistence(timeout: 8))
                settings.tap()
                XCTAssertTrue(app.navigationBars["Connection"].waitForExistence(timeout: 8))
                let dark = app.buttons["appearance.dark"]
                for _ in 0 ..< 4 {
                    if dark.exists, dark.isHittable { break }
                    app.swipeUp()
                }
                XCTAssertTrue(dark.wait(for: \.isHittable, toEqual: true, timeout: 5))
            }

            openAppearance()
            let original = ["system", "light", "dark"].first { app.buttons["appearance." + $0].isSelected }
            XCTAssertNotNil(original)
            defer {
                if let original { app.buttons["appearance." + original].tap() }
            }
            for option in ["light", "dark"] {
                let button = app.buttons["appearance." + option]
                button.tap()
                XCTAssertTrue(button.wait(for: \.isSelected, toEqual: true, timeout: 5))
                let shot = XCTAttachment(screenshot: app.screenshot())
                shot.name = "Appearance-" + option
                shot.lifetime = .keepAlways
                add(shot)
            }
            app.buttons["Done"].tap()
            openAppearance()
            XCTAssertTrue(app.buttons["appearance.dark"].isSelected)
            app.buttons["appearance.system"].tap()
            XCTAssertTrue(app.buttons["appearance.system"].isSelected)
        }

        func testConnectionSettingsShowThePrivacyNoticeWithoutSigningIn() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture"]
            app.launch()
            XCTAssertTrue(app.buttons["Start Live Activity"].waitForExistence(timeout: 15))
            let settings = app.descendants(matching: .any)["connection.open"].firstMatch
            if !settings.exists || !settings.isHittable {
                app.navigationBars.buttons["Sessions"].tap()
            }
            XCTAssertTrue(settings.waitForExistence(timeout: 8))
            settings.tap()
            XCTAssertTrue(app.navigationBars["Connection"].waitForExistence(timeout: 8))
            let notice = app.descendants(matching: .any)["Slipgates Privacy Notice"].firstMatch
            for _ in 0 ..< 4 {
                if notice.exists, notice.isHittable { break }
                app.swipeUp()
            }
            XCTAssertTrue(notice.wait(for: \.isHittable, toEqual: true, timeout: 4))
        }

        func testFollowingDemoSessionsStartsAndEndsALiveActivity() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture"]
            app.launch()
            let start = app.buttons["Start Live Activity"]
            XCTAssertTrue(start.waitForExistence(timeout: 15))
            start.tap()
            let end = app.buttons["End Live Activity"]
            XCTAssertTrue(end.waitForExistence(timeout: 8))
            XCUIDevice.shared.press(.home)
            XCTAssertTrue(app.wait(for: .runningBackground, timeout: 8))
            app.activate()
            XCTAssertTrue(app.wait(for: .runningForeground, timeout: 8))
            XCTAssertTrue(end.wait(for: \.isHittable, toEqual: true, timeout: 8))
            end.tap()
            XCTAssertTrue(start.waitForExistence(timeout: 8))
        }

        func testWaitingLinkOpensOnlyQuestionsAndSessionsLinkRestoresAllRows() throws {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture"]
            app.launch()
            XCTAssertTrue(app.buttons["Start Live Activity"].waitForExistence(timeout: 15))
            let waiting = app.descendants(matching: .any)["session.preview:preview-review"]
            let working = app.descendants(matching: .any)["session.preview:preview-build"]
            try app.open(XCTUnwrap(URL(string: "agentbridge://sessions/waiting")))
            XCTAssertTrue(waiting.waitForExistence(timeout: 8))
            XCTAssertTrue(working.waitForNonExistence(timeout: 8))
            try app.open(XCTUnwrap(URL(string: "agentbridge://sessions")))
            XCTAssertTrue(working.waitForExistence(timeout: 8))
        }

        func testLongPressRenamesASessionAndResetRestoresItsOriginalTitle() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture"]
            app.launch()
            let rows = app.descendants(matching: .any).matching(identifier: "session.preview:preview-build")
            let row = rows.firstMatch
            let editor = app.textFields["session.name"]
            let original = "Build protocol compatibility tests"
            let alias = "Release checks"

            func openEditor() {
                XCTAssertTrue(row.wait(for: \.isHittable, toEqual: true, timeout: 8))
                row.press(forDuration: 1)
                let rename = app.buttons.matching(NSPredicate(format: "identifier == 'session.rename' OR label == 'Rename…'")).firstMatch
                XCTAssertTrue(rename.wait(for: \.isHittable, toEqual: true, timeout: 8))
                rename.tap()
                XCTAssertTrue(editor.wait(for: \.isHittable, toEqual: true, timeout: 8))
            }

            func checkTitle(_ title: String) {
                XCTAssertTrue(editor.waitForNonExistence(timeout: 8))
                let titled = rows.matching(NSPredicate(format: "label CONTAINS %@", title)).firstMatch
                XCTAssertTrue(titled.waitForExistence(timeout: 8))
            }

            XCTAssertTrue(app.buttons["Start Live Activity"].waitForExistence(timeout: 15))
            if !row.exists || !row.isHittable {
                app.navigationBars.buttons.element(boundBy: 0).tap()
            }
            checkTitle(original)
            openEditor()
            editor.tap()
            editor.typeKey("a", modifierFlags: .command)
            editor.typeText(alias)
            app.buttons["session.rename.save"].tap()
            checkTitle(alias)

            openEditor()
            editor.tap()
            editor.typeKey("a", modifierFlags: .command)
            editor.typeText("Discard this")
            app.buttons["session.rename.cancel"].tap()
            checkTitle(alias)

            openEditor()
            app.buttons["session.rename.reset"].tap()
            checkTitle(original)
            XCTAssertFalse(row.label.contains(alias))
        }

        #if targetEnvironment(simulator)
            func testMicrophoneDenialReturnsToTheSameDraftAndAllowsAnotherTap() {
                checkMicrophonePermission(allow: false)
            }

            func testGrantingMicrophoneAccessReturnsToTheSameDraftAndAllowsAnotherTap() {
                checkMicrophonePermission(allow: true)
            }

            private func checkMicrophonePermission(allow: Bool) {
                continueAfterFailure = false
                let app = XCUIApplication()
                app.resetAuthorizationStatus(for: .microphone)
                defer {
                    app.terminate()
                    app.resetAuthorizationStatus(for: .microphone)
                }
                app.launchArguments = ["--ui-fixture", "--preview-chat", "--dictation-permission-check"]
                app.launch()
                let input = app.descendants(matching: .any)["conversation.input"]
                let start = app.buttons["conversation.dictate"]
                let send = app.buttons["conversation.send"]
                let response = app.staticTexts[allow ? "Microphone permission granted."
                    : "Allow microphone access for Slipgates in Settings → Privacy & Security → Microphone."]
                let draft = "Keep this draft."
                XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))
                input.tap()
                input.typeText(draft)
                for attempt in 0 ..< 2 {
                    XCTAssertTrue(start.wait(for: \.isHittable, toEqual: true, timeout: 8))
                    start.tap()
                    let alert = XCUIApplication(bundleIdentifier: "com.apple.springboard").alerts.firstMatch
                    if attempt == 0 {
                        XCTAssertTrue(alert.waitForExistence(timeout: 8))
                        let choice = allow ? alert.buttons.matching(identifier: "kTCCServiceMicrophone-allow-button").firstMatch :
                            alert.buttons.matching(NSPredicate(format: "label CONTAINS[c] 'Allow' AND label BEGINSWITH[c] 'Don'")).firstMatch
                        XCTAssertTrue(choice.exists)
                        choice.tap()
                    }
                    XCTAssertTrue(response.waitForExistence(timeout: 8))
                    XCTAssertFalse(alert.exists)
                    XCTAssertEqual(input.value as? String, draft)
                    XCTAssertTrue(send.isEnabled)
                    XCTAssertFalse(app.staticTexts["Simulated delivery"].exists)
                    app.buttons["conversation.dictation.cancel"].tap()
                }
            }
        #endif

        func testCancellingDictationPreservesTheDraftAndStoppingInsertsWithoutSending() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture", "--preview-chat", "--simulated-dictation"]
            app.launch()
            let input = app.descendants(matching: .any)["conversation.input"]
            let start = app.buttons["conversation.dictate"]
            let cancel = app.buttons["conversation.dictation.cancel"]
            let stop = app.buttons["conversation.dictation.stop"]
            let send = app.buttons["conversation.send"]
            let delivery = app.staticTexts["Simulated delivery"]
            let draft = "Review."
            XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))
            XCTAssertTrue(start.isHittable)
            XCTAssertTrue(app.frame.contains(start.frame))
            XCTAssertLessThanOrEqual(start.frame.maxX, send.frame.minX)
            XCTAssertGreaterThanOrEqual(start.frame.width, 44)
            input.tap()
            input.typeText(draft)
            XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))

            start.tap()
            XCTAssertTrue(cancel.wait(for: \.isHittable, toEqual: true, timeout: 8))
            XCTAssertTrue(app.staticTexts["Check the draft"].exists)
            let preview = XCTAttachment(screenshot: app.screenshot())
            preview.name = "Dictation preview"
            preview.lifetime = .keepAlways
            add(preview)
            XCTAssertFalse(send.isEnabled)
            XCTAssertEqual(input.value as? String, draft)
            cancel.tap()
            XCTAssertTrue(start.wait(for: \.isHittable, toEqual: true, timeout: 8))
            XCTAssertEqual(input.value as? String, draft)
            XCTAssertTrue(send.isEnabled)
            XCTAssertFalse(delivery.exists)

            start.tap()
            XCTAssertTrue(stop.wait(for: \.isHittable, toEqual: true, timeout: 8))
            XCTAssertFalse(send.isEnabled)
            stop.tap()
            XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))
            XCTAssertEqual(input.value as? String, "Review. Check the draft")
            XCTAssertFalse(delivery.exists)

            // A send clears the draft while the editor may still report the old caret.
            send.tap()
            XCTAssertTrue(delivery.waitForExistence(timeout: 8))
            XCTAssertFalse(send.isEnabled)
            XCTAssertTrue(start.wait(for: \.isHittable, toEqual: true, timeout: 8))
            start.tap()
            XCTAssertTrue(stop.wait(for: \.isHittable, toEqual: true, timeout: 8))
            stop.tap()
            XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))
            XCTAssertEqual(input.value as? String, "Check the draft")
        }

        func testQueuedReplyClearsTheAcceptedDraftAndUnlocksTheNextMessage() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture", "--preview-chat", "--preview-queued"]
            app.launch()
            let input = app.descendants(matching: .any)["conversation.input"]
            let send = app.buttons["conversation.send"]
            let queued = app.staticTexts["Queued · Waiting for the session"]
            let queuedMessage = app.descendants(matching: .any)["conversation.queued.message"]
            let unconfirmed = app.buttons["Delivery unconfirmed · Review"]
            let delivered = app.staticTexts["Simulated delivery"]
            let first = "Check the draft"

            func assertPendingOnly() {
                XCTAssertTrue(queued.waitForExistence(timeout: 8))
                XCTAssertTrue(queuedMessage.waitForExistence(timeout: 8))
                XCTAssertTrue(queuedMessage.label.contains(first))
                XCTAssertFalse(app.staticTexts[first].exists)
                XCTAssertFalse(app.staticTexts["You, \(first)"].exists)
                XCTAssertFalse(unconfirmed.exists)
            }

            func selectSession(_ id: String) {
                let row = app.descendants(matching: .any)["session.preview:\(id)"]
                if !row.exists || !row.isHittable {
                    app.navigationBars.buttons.element(boundBy: 0).tap()
                }
                XCTAssertTrue(row.wait(for: \.isHittable, toEqual: true, timeout: 8))
                row.tap()
            }

            func sendMessage(_ draft: String) {
                XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))
                input.tap()
                input.typeText(draft)
                XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))
                XCTAssertEqual(input.value as? String, draft)
                send.tap()
            }

            sendMessage(first)
            assertPendingOnly()
            let value = input.value as? String ?? ""
            XCTAssertTrue(value.isEmpty || value == input.placeholderValue)
            XCTAssertFalse(send.isEnabled)
            XCTAssertFalse(delivered.exists)

            XCUIDevice.shared.press(.home)
            XCTAssertTrue(app.wait(for: .runningBackground, timeout: 8))
            app.activate()
            XCTAssertTrue(app.wait(for: .runningForeground, timeout: 8))
            assertPendingOnly()

            sendMessage("Review the tests")
            XCTAssertTrue(delivered.waitForExistence(timeout: 8))
            assertPendingOnly()
            XCTAssertFalse(send.isEnabled)

            selectSession("preview-review")
            XCTAssertTrue(app.buttons["Answer question"].waitForExistence(timeout: 8))
            XCTAssertTrue(queuedMessage.waitForNonExistence(timeout: 8))
            XCTAssertFalse(queued.exists)

            selectSession("preview-build")
            XCTAssertTrue(send.wait(for: \.isHittable, toEqual: true, timeout: 8))
            assertPendingOnly()
        }

        func testComposerTargetsRemainSeparateAndReachableWhileEditing() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture", "--preview-chat"]
            app.launch()
            let input = app.descendants(matching: .any)["conversation.input"]
            XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))
            input.tap()
            input.typeText("Check the latest build")
            let addFile = app.buttons["Add attachment"]
            let dictate = app.buttons["conversation.dictate"]
            let send = app.buttons["conversation.send"]
            XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))
            for button in [addFile, dictate, send] {
                XCTAssertTrue(button.wait(for: \.isHittable, toEqual: true, timeout: 5))
                XCTAssertGreaterThanOrEqual(button.frame.width, 44)
                XCTAssertGreaterThanOrEqual(button.frame.height, 44)
            }
            XCTAssertLessThanOrEqual(addFile.frame.maxX, dictate.frame.minX)
            XCTAssertLessThanOrEqual(dictate.frame.maxX, send.frame.minX)
            XCTAssertEqual(input.value as? String, "Check the latest build")
            let image = XCTAttachment(screenshot: app.screenshot())
            image.name = "Composer-glass"
            image.lifetime = .keepAlways
            add(image)
        }

        func testInlineDraftStaysWithItsSessionAndOnlySendsAfterReturning() {
            continueAfterFailure = false
            let app = XCUIApplication()
            app.launchArguments = ["--ui-fixture", "--preview-chat"]
            app.launch()
            let input = app.descendants(matching: .any)["conversation.input"]
            let send = app.buttons["conversation.send"]
            let delivery = app.descendants(matching: .any)["Simulated delivery"]
            let draft = "Review the changes"
            XCTAssertTrue(input.wait(for: \.isHittable, toEqual: true, timeout: 15))
            XCTAssertTrue(send.waitForExistence(timeout: 8))
            XCTAssertFalse(send.isEnabled)
            input.tap()
            input.typeText(draft)
            XCTAssertTrue(send.wait(for: \.isEnabled, toEqual: true, timeout: 8))

            XCTAssertEqual(input.value as? String, draft)
            func showSidebar(_ row: XCUIElement) {
                if !row.exists || !row.isHittable {
                    app.navigationBars.buttons.element(boundBy: 0).tap()
                }
            }
            let waiting = app.descendants(matching: .any)["session.preview:preview-review"]
            showSidebar(waiting)
            XCTAssertTrue(waiting.wait(for: \.isHittable, toEqual: true, timeout: 8))
            waiting.tap()
            XCTAssertTrue(app.buttons["Answer question"].waitForExistence(timeout: 8))
            XCTAssertTrue(send.waitForNonExistence(timeout: 8))
            XCTAssertTrue(input.waitForExistence(timeout: 8))
            XCTAssertNotEqual(input.value as? String, draft)
            XCTAssertFalse(delivery.exists)

            let working = app.descendants(matching: .any)["session.preview:preview-build"]
            showSidebar(working)
            XCTAssertTrue(working.wait(for: \.isHittable, toEqual: true, timeout: 8))
            working.tap()
            XCTAssertTrue(send.wait(for: \.isHittable, toEqual: true, timeout: 8))
            XCTAssertEqual(input.value as? String, draft)
            XCTAssertFalse(delivery.exists)
            send.tap()
            XCTAssertTrue(delivery.waitForExistence(timeout: 8))
            XCTAssertFalse(send.isEnabled)
            XCTAssertNotEqual(input.value as? String, draft)
        }
    }
#endif
