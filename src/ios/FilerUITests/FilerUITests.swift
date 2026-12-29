import XCTest

/// Uses the real app on a simulator with the real desktop engine; see tests/interoperability/ios-app.sh.
@MainActor
final class FilerUITests: XCTestCase {
    private let app = XCUIApplication()

    override func setUp() async throws { continueAfterFailure = false }

    private func shot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name
        attachment.lifetime = .keepAlways
        add(attachment)
    }

    private func tap(_ element: XCUIElement, _ timeout: TimeInterval = 20, file: StaticString = #filePath, line: UInt = #line) {
        guard element.waitForExistence(timeout: timeout) else {
            shot("missing")
            return XCTFail("\(element) did not appear", file: file, line: line)
        }
        element.tap()
    }

    func test1ConnectAndReceive() throws {
        let work = try XCTUnwrap(ProcessInfo.processInfo.environment["FILER_WORK"])
        app.launch()
        XCTAssertTrue(app.buttons["Scan code"].waitForExistence(timeout: 30))
        shot("1 connect")

        tap(app.buttons["Type the code instead"])
        let details = try String(contentsOfFile: work + "/typed", encoding: .utf8).split(separator: " ").map(String.init)
        tap(app.textFields.element(boundBy: 0))
        app.textFields.element(boundBy: 0).typeText(details[0])
        let port = app.textFields.element(boundBy: 1)
        port.tap()
        port.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 6) + details[1])
        app.textFields.element(boundBy: 2).tap()
        app.textFields.element(boundBy: 2).typeText(details[2])
        shot("2 typed")
        tap(app.navigationBars.buttons["Connect"])

        // The computer sends as soon as it is connected, so the question comes at once.
        tap(app.alerts["Receive files?"].buttons["Receive"])
        XCTAssertTrue(app.staticTexts["Connected to CI desktop"].waitForExistence(timeout: 10))
        XCTAssertTrue(app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Done and verified'")).firstMatch
            .waitForExistence(timeout: 60))
        shot("3 received")
    }

    func test2ShareSheet() throws {
        let photos = XCUIApplication(bundleIdentifier: "com.apple.mobileslideshow")
        photos.launch()
        let photo = photos.images.matching(NSPredicate(format: "label BEGINSWITH 'Photo'")).firstMatch
        XCTAssertTrue(photo.waitForExistence(timeout: 30))
        // A fresh simulator greets with a sheet or two, some time after the photos are there.
        for label in ["Continue", "Not Now", "Continue"] where photos.buttons[label].waitForExistence(timeout: 6) {
            photos.buttons[label].tap()
            sleep(2)
        }
        // The grid says it cannot be tapped, so tap its position.
        photo.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.5)).tap()
        sleep(2)
        shot("4a photo open")
        tap(photos.buttons["Share"].firstMatch)
        let filer = photos.cells["Filer"].firstMatch
        XCTAssertTrue(photos.cells.firstMatch.waitForExistence(timeout: 20))
        sleep(3)
        shot("4b share sheet")
        if !filer.waitForExistence(timeout: 5) { photos.cells["More"].firstMatch.tap() }
        tap(filer)
        sleep(8)
        shot("5 after sharing") // Shows whether iOS let the extension open the app.
        app.activate()
        XCTAssertTrue(app.staticTexts["1 file ready to send"].waitForExistence(timeout: 20))
        shot("6 ready to send")
        // The computer was remembered in the first test, so the app reconnects without a code.
        let send = app.buttons.matching(NSPredicate(format: "label == 'Send' AND enabled == true")).firstMatch
        for _ in 0..<2 where app.alerts["Receive files?"].waitForExistence(timeout: 15) { app.alerts.buttons["Decline"].tap() }
        tap(send)
        // The first test's transfer is still listed, so wait for the second one.
        let done = app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'Done and verified'"))
        for _ in 0..<60 where done.count < 2 { sleep(1) }
        shot("7 sent")
        XCTAssertEqual(done.count, 2)
    }
}
