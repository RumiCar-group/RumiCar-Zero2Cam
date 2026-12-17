// The installed iPhone application on the simulator, operated by touches as a
// user does, against the car stand (mobile/car-stand) on the same Mac.  What the
// car does is read from the stand's PWM files.
import XCTest

final class DriveUITest: XCTestCase {
    private let app = XCUIApplication(bundleIdentifier: "com.rumicar.drivemanager")
    private let stand = ProcessInfo.processInfo.environment["STAND"] ?? "/tmp/stand"
    private let pictures = ProcessInfo.processInfo.environment["PICTURES"] ?? "/tmp/pictures"

    private func number(_ channel: Int, _ file: String) -> Double? {
        (try? String(contentsOfFile: "\(stand)/pwmchip/pwm\(channel)/\(file)", encoding: .utf8)).flatMap { Double($0.trimmingCharacters(in: .whitespacesAndNewlines)) }
    }

    /// Forward minus reverse duty, -1..1.  An empty file is a write in progress.
    private func drive() -> Double {
        for _ in 0..<100 {
            if let d0 = number(0, "duty_cycle"), let d1 = number(1, "duty_cycle"), let p0 = number(0, "period"), let p1 = number(1, "period"), p0 > 0, p1 > 0 {
                return d0 / p0 - d1 / p1
            }
            usleep(2000)
        }
        return .nan
    }

    private func element(_ id: String) -> XCUIElement {
        app.descendants(matching: .any).matching(identifier: id).firstMatch
    }

    private func waitFor(_ what: String, _ seconds: Double = 5, _ condition: () -> Bool) {
        let end = Date().addingTimeInterval(seconds)
        while !condition() {
            if Date() > end {
                print("FAIL \(what) (drive \(drive()))")
                picture("99-failure")
                XCTFail(what)
                return
            }
            usleep(50_000)
        }
        print("OK   \(what)")
    }

    private func picture(_ name: String) {
        try? XCUIScreen.main.screenshot().pngRepresentation.write(to: URL(fileURLWithPath: "\(pictures)/\(name).png"))
    }

    /// Presses the pad at a point (0..1 from its top left); what the car's motors got meanwhile.
    private func pressPad(_ x: Double, _ y: Double, _ seconds: Double = 4) -> [Double] {
        var samples: [Double] = []
        let lock = NSLock()
        var running = true
        let done = expectation(description: "watched")
        DispatchQueue.global(qos: .userInteractive).async {
            while true {
                let v = self.drive()
                lock.lock()
                samples.append(v)
                let go = running
                lock.unlock()
                if !go { break }
                usleep(10_000)
            }
            done.fulfill()
        }
        element("pad").coordinate(withNormalizedOffset: CGVector(dx: x, dy: y)).press(forDuration: seconds)
        lock.lock(); running = false; lock.unlock()
        wait(for: [done], timeout: 10)
        return samples
    }

    /// The motors had such a duty for five readings in a row (one reading may fall between the two files' writes).
    private func held(_ samples: [Double], _ condition: (Double) -> Bool) -> Bool {
        var run = 0
        for v in samples {
            run = condition(v) ? run + 1 : 0
            if run == 5 { return true }
        }
        return false
    }

    func testDriving() throws {
        continueAfterFailure = false
        app.launch()
        if !element("connect").waitForExistence(timeout: 90) {
            picture("99-failure")
            print("state \(app.state.rawValue)\n\(app.debugDescription)")
            XCTFail("the application does not show its page")
            return
        }
        picture("01-start")

        element("tab-settings").tap()
        let host = element("host")
        for _ in 0..<5 where !host.isHittable { app.swipeUp() }
        element("join-wifi").switches.firstMatch.exists ? element("join-wifi").switches.firstMatch.tap() : element("join-wifi").tap()
        host.coordinate(withNormalizedOffset: CGVector(dx: 0.95, dy: 0.5)).tap()
        host.typeText(String(repeating: XCUIKeyboardKey.delete.rawValue, count: 20) + "127.0.0.1\n")
        waitFor("the address is entered") { (host.value as? String) == "127.0.0.1" }
        picture("02-settings")
        element("tab-drive").tap()

        element("connect").tap()
        waitFor("connected", 20) { self.element("connection").label == "接続済み" }
        sleep(2)
        picture("03-connected")
        element("mode-manual").tap()
        sleep(1)

        var motors = pressPad(0.5, 0.02)
        waitFor("finger at the top of the pad: forward at 153/255", 0) { held(motors) { abs($0 - 0.6) < 0.02 } && !held(motors) { $0 < -0.05 } }
        waitFor("finger off: the car stops", 3) { drive() == 0 }
        motors = pressPad(0.1, 0.98)
        waitFor("finger down left: reverse", 0) { held(motors) { abs($0 + 0.6) < 0.02 } && !held(motors) { $0 > 0.05 } }
        waitFor("finger off: the car stops", 3) { drive() == 0 }
        picture("04-manual")

        element("estop").tap()
        sleep(1)
        picture("05-estop")
        motors = pressPad(0.5, 0.02, 2)
        waitFor("e-stop: the pad does not drive", 0) { !held(motors) { $0 != 0 } }
        element("estop-clear").tap()
        sleep(1)
        motors = pressPad(0.5, 0.02)
        waitFor("cleared: the pad drives", 0) { held(motors) { $0 > 0.3 } }

        XCUIDevice.shared.press(.home)
        sleep(3)
        app.activate()
        waitFor("back from the background: connected again", 20) { self.element("connection").label == "接続済み" }
        sleep(1)
        motors = pressPad(0.5, 0.02)
        waitFor("drives on a new press", 0) { held(motors) { $0 > 0.3 } }

        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(3)
        picture("06-landscape")
        motors = pressPad(0.5, 0.02)
        waitFor("sideways: the pad drives", 0) { held(motors) { $0 > 0.3 } }
        XCUIDevice.shared.orientation = .portrait
        sleep(2)

        element("tab-status").tap()
        sleep(1)
        picture("07-status")
        element("tab-log").tap()
        sleep(1)
        picture("08-log")
        element("tab-drive").tap()
        element("connect").tap()
        waitFor("disconnected") { self.element("connection").label == "切断" }
        picture("09-disconnected")
        print("all checks passed")
    }
}
