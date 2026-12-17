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

    /// The motors had such a duty for so many readings in a row (one reading may fall between the two files' writes).
    private func held(_ samples: [Double], _ condition: (Double) -> Bool) -> Bool {
        longest(samples, condition) >= 5
    }

    private func longest(_ samples: [Double], _ condition: (Double) -> Bool) -> Int {
        var most = 0
        var run = 0
        for v in samples {
            run = condition(v) ? run + 1 : 0
            most = max(most, run)
        }
        return most
    }

    /// What the motors got, as duty x readings (those that lasted).
    private func runs(_ samples: [Double]) -> String {
        var runs: [String] = []
        var from = 0
        for i in 1...samples.count where i == samples.count || abs(samples[i] - samples[from]) > 0.001 {
            if i - from >= 3 { runs.append(String(format: "%.2f x%d", samples[from], i - from)) }
            from = i
        }
        return runs.joined(separator: ", ")
    }

    /// The pad drives as expected, and never the other way.  Up to three presses: on a busy Mac the application may be
    /// held up so long that it stops the car for safety, and then it takes a new press, as it should.
    private func drives(_ what: String, _ x: Double, _ y: Double, not wrong: (Double) -> Bool = { $0 < -0.05 }, _ expected: (Double) -> Bool) {
        for press in 1...3 {
            let samples = pressPad(x, y)
            // A command the other way lasts as long as the press.  Between the writes of the two PWM files (free, brake) a busy
            // Mac may stop the car's program for some readings.
            if longest(samples, wrong) >= 20 {
                print("     press \(press), the other way: \(runs(samples))")
                break
            }
            if longest(samples, expected) >= 50 {   // for a good half second at least: not the start kick (20 ms at up to the limit)
                print("OK   \(what)" + (press > 1 ? " (press \(press))" : ""))
                return
            }
            print("     press \(press): \(runs(samples))")
            element("tab-log").tap()
            sleep(1)
            for line in app.staticTexts.allElementsBoundByIndex.prefix(30) where line.label.contains(":") { print("       \(line.label)") }
            element("tab-drive").tap()
            sleep(2)
        }
        waitFor(what, 0) { false }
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

        // 2 % from the edge: y = 0.96, less the stop zone of 0.12 -> 0.84 / 0.88 of the limit of 153 = 146.
        let duty = 146.0 / 255
        drives("finger near the top of the pad: forward at 146/255", 0.5, 0.02) { abs($0 - duty) < 0.01 }
        waitFor("finger off: the car stops", 3) { drive() == 0 }
        drives("finger down left: reverse", 0.1, 0.98, not: { $0 > 0.05 }) { abs($0 + duty) < 0.01 }
        waitFor("finger off: the car stops", 3) { drive() == 0 }
        picture("04-manual")

        element("estop").tap()
        sleep(1)
        picture("05-estop")
        let motors = pressPad(0.5, 0.02, 2)
        waitFor("e-stop: the pad does not drive", 0) { !held(motors) { $0 != 0 } }
        element("estop-clear").tap()
        sleep(1)
        drives("cleared: the pad drives", 0.5, 0.02) { $0 > 0.3 }

        XCUIDevice.shared.press(.home)
        sleep(3)
        app.activate()
        waitFor("back from the background: connected again", 20) { self.element("connection").label == "接続済み" }
        sleep(1)
        drives("drives on a new press", 0.5, 0.02) { $0 > 0.3 }

        XCUIDevice.shared.orientation = .landscapeLeft
        sleep(3)
        picture("06-landscape")
        drives("sideways: the pad drives", 0.5, 0.02) { $0 > 0.3 }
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
