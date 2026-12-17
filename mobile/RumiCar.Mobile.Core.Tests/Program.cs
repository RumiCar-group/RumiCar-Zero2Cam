// DriveSession (the mobile drive manager without its screens) against the real
// rumicar-core of mobile/car-stand, over TCP on 127.0.0.1.  What the car does is
// read where the car writes it: the duty in its PWM files.
// Usage: RumiCar.Mobile.Core.Tests <work directory of mobile/car-stand/run.sh> <repository root>
using System.Diagnostics;
using RumiCar.Mobile.Core;
using RumiCar.Mobile.Core.Tests;
using RumiCar.Protocol.Control;
using RumiCar.Protocol.Link;

var work = Path.GetFullPath(args[0]);
var root = Path.GetFullPath(args[1]);
var failures = 0;
var ui = new UiThread();

ui.Run(async () =>
{
    using var car = new Car(work, root);
    var data = Path.Combine(Path.GetTempPath(), "rumicar-mobile-test-" + Environment.ProcessId);
    car.SetThrottled("0");
    car.Start();

    var network = new Network();
    var state = new DriveState { Host = "127.0.0.1" };
    var session = new DriveSession(state, network, ui.Post, "0.8.0") { DataRoot = data };
    var frames = 0;
    IReadOnlyList<OverlayBox> boxes = [];
    var stale = 0;
    (double X, double Y)? marker = null;
    session.FrameReady += (f, b) => { if (f.Jpeg.Length > 0) { frames++; boxes = b; } };
    session.ImageStale += () => stale++;
    session.PadMarkerChanged += m => marker = m;
    var ticking = true;
    var ticker = TickAsync();

    async Task TickAsync()
    {
        while (ticking)
        {
            session.Tick();
            await Task.Delay(DriveSession.TickInterval);
        }
    }

    async Task Check(string what, Func<bool> condition, double seconds = 3)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed.TotalSeconds > seconds)
            {
                Console.WriteLine("FAIL " + what + $"  [mode {state.Mode}, {state.ConnectionState}, estop {state.EStop}, drive {car.Drive}, {state.ManualStatus}]");
                failures++;
                return;
            }
            await Task.Delay(20);
        }
        Console.WriteLine($"OK   {what} ({clock.Elapsed.TotalSeconds:F2} s)");
    }

    // True for the whole time given.
    async Task Holds(string what, Func<bool> condition, double seconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (!condition())
            {
                Console.WriteLine("FAIL " + what + $"  [after {clock.Elapsed.TotalSeconds:F2} s; mode {state.Mode}, estop {state.EStop}, drive {car.Drive}]");
                failures++;
                return;
            }
            await Task.Delay(20);
        }
        Console.WriteLine("OK   " + what);
    }

    bool Logged(string text) => state.Log.Any(l => l.Contains(text, StringComparison.Ordinal));
    bool Forward() { var (f, r) = car.Drive; return f > r + 0.1; }

    Console.WriteLine("--- connection");
    await session.ToggleConnectionAsync();
    await Check("connected", () => state.Connected && state.Mode == DriveMode.RecordOnly);
    await Check("the car's network was asked for", () => network.Joins >= 1 && network.LastSsid == "RumiCar");
    await Check("images arrive", () => frames > 20);
    await Check("status shown", () => state.PackInfo.StartsWith("stand-cam 0.1.0", StringComparison.Ordinal) && state.Tof.EndsWith("-3 範囲外", StringComparison.Ordinal) && state.EStop == "なし");
    await Check("detector boxes: red on its cell, green on its cell", () =>
        boxes.Any(b => b is { Color: OverlayColor.Red, Width: < 100 }) && boxes.Any(b => b is { Color: OverlayColor.Green, Width: < 100 }));
    var without = 0;
    session.FrameReady += (_, b) => { if (b.Count == 0) without++; };
    await Task.Delay(1500);
    await Check("every image comes with its boxes", () => without == 0, 0);
    await Check("record_only: the motors stand", () => car.Stopped);

    Console.WriteLine("--- manual driving");
    session.PadDown(0, 1);
    await Holds("the pad does nothing outside manual mode", () => car.Stopped && marker is null, 0.5);
    await session.SetModeAsync(DriveMode.Manual);
    await Check("manual mode", () => state.ManualEnabled);
    session.PadDown(0, 1);
    await Check("pad up: forward at the cap 153/255", () => car.Drive is var (f, r) && Math.Abs(f - r - 153 / 255.0) < 0.01);
    await Task.Delay(1000);   // past the start kick and the acceleration
    await Holds("... and stays there", () => car.Drive is var (f, r) && Math.Abs(f - r - 153 / 255.0) < 0.01, 1);
    await Check("marker at the top", () => marker is { X: 0, Y: > 0.99 });
    session.PadMove(-0.9, -1);
    await Check("pad down left: reverse, RC_steer(LEFT)", () => car.Drive is var (f, r) && r > f + 0.1 && state.Command.StartsWith("RC_steer(LEFT)", StringComparison.Ordinal));
    session.PadUp();
    await Check("released: the car stops", () => car.Stopped && state.Command.StartsWith("RC_steer(CENTER)", StringComparison.Ordinal), 0.5);

    Console.WriteLine("--- emergency stop");
    session.PadDown(0, 1);
    await Check("driving", Forward);
    await session.EStopAsync();
    await Check("e-stop: the car brakes", () => car.Stopped && state.EStopActive, 0.5);
    session.PadMove(0, 0.9);
    await Holds("the finger still on the pad does not drive", () => car.Stopped, 0.5);
    await Holds("an e-stop that was asked for stays", () => state.EStopActive, 1.5);
    await session.EStopClearAsync();
    await Check("cleared", () => !state.EStopActive);
    await Holds("the car stands until the pad is pressed again", () => car.Stopped, 0.5);
    session.PadDown(0, 1);
    await Check("drives on a new press", Forward);

    Console.WriteLine("--- the application loses the front, then goes to the background");
    session.Deactivated();
    await Check("deactivated: the car stops", () => car.Stopped, 0.5);
    session.PadDown(0, 1);
    await Check("driving", Forward);
    await session.SuspendAsync();
    await Check("background: connection closed, the car stops", () => car.Stopped && !state.Connected, 1);
    await Check("the car saw the end in manual mode", () => car.Log.Any(l => l.Contains("PC disconnected in manual mode", StringComparison.Ordinal)));
    await Task.Delay(1000);
    await session.ResumeAsync();
    await Check("back: connected again, the link's e-stop cleared", () => state.Connected && state.IsManual && !state.EStopActive && Logged("自動で解除しました"), 5);
    await Holds("the car stands", () => car.Stopped, 0.5);
    session.PadDown(0, 1);
    await Check("drives on a new press", Forward);
    session.PadUp();

    Console.WriteLine("--- drive settings");
    state.ManualMaxDrive = 100;
    state.PadSteerStrength = true;
    await Check("saved on the car", () => Logged("手動の最大出力 100、パッドの操舵の強さ 横位置に比例"));
    session.PadDown(0.5, 1);
    await Check("the new cap and the steering strength", () => car.Drive is var (f, r) && Math.Abs(f - r - 100 / 255.0) < 0.01 && state.Command.StartsWith("RC_steer(RIGHT, 128)", StringComparison.Ordinal));
    session.PadUp();

    Console.WriteLine("--- recording");
    var listChanges = 0;
    session.RecordingsChanged += () => listChanges++;
    state.Scenario = "壁のみ/試験";
    session.ToggleRecording();
    await Check("recording", () => state.Recording && Directory.Exists(session.RecordingDirectory));
    await Task.Delay(2000);
    await Check("listed as in progress", () => Recordings.List(data, session.RecordingDirectory) is [{ InProgress: true }]);
    session.ToggleRecording();
    await Check("stopped", () => !state.Recording && listChanges == 2);
    var recordings = Recordings.List(data);
    await Check("in the list with its scenario and length", () => recordings is [{ Scenario: "壁のみ/試験", Frames: >= 35, Images: >= 30, Length.TotalSeconds: > 1.5 }]);
    var description = File.ReadAllText(Path.Combine(recordings[0].Directory, "session.json"));
    await Check("the description names the car and its pack", () => description.Contains("\"core_version\": \"0.8.0+stand\"") && description.Contains("\"id\": \"stand-cam\"") && description.Contains("\"mode_at_start\": \"manual\""));
    var zip = Recordings.Export(recordings[0], Path.Combine(data, "export"), null, CancellationToken.None);
    System.IO.Compression.ZipFile.ExtractToDirectory(zip, Path.Combine(data, "pc", "sessions"));
    var unpacked = Recordings.List(Path.Combine(data, "pc"));
    await Check("the ZIP file unpacks to the same recording", () => unpacked.Count == 1 && unpacked[0] with { Directory = "" } == recordings[0] with { Directory = "" });
    var video = RumiCar.Protocol.Recording.SessionVideo.Build(unpacked[0].Directory);
    await Check("the PC's video maker reads it", () => video is { Width: 320, Height: 240, FramesMissingFile: 0, DurationSeconds: > 1.5 });

    state.AutoRecord = true;

    Console.WriteLine("--- versions");
    MemoryStream Zip(string folder, string inside)
    {
        var bytes = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(bytes, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            foreach (var f in Directory.GetFiles(folder))
            {
                using var entry = z.CreateEntry(inside + Path.GetFileName(f)).Open();
                entry.Write(File.ReadAllBytes(f));
            }
        bytes.Position = 0;
        return bytes;
    }
    var send = Path.Combine(data, "send");
    VersionItem? Item(string name) => state.InstalledVersions.FirstOrDefault(v => v.Version.DirectoryName == name);
    await Check("the list, with what is in use", () => Item("stand-cam-0.1.0") is { IsCurrent: true } && state.InstalledVersions.Count(v => v.IsCurrent) == 2 && Item("base-tof-0.3.0") is { CanDelete: true, CanActivate: true });
    await session.ActivateAsync(Item("base-tof-0.3.0")!);
    await Check("a pack of another logic brings its logic", () => state.PackInfo.StartsWith("base-tof 0.3.0", StringComparison.Ordinal) && state.Versions.StartsWith("tof_drive", StringComparison.Ordinal) && Item("base-tof-0.3.0")!.IsCurrent && Item("stand-cam-0.1.0")!.IsPrevious);
    await session.RollbackAsync("pack");
    await Check("back: both halves", () => state.PackInfo.StartsWith("stand-cam 0.1.0", StringComparison.Ordinal) && Item("stand-cam-0.1.0")!.IsCurrent);
    var sample = Path.Combine(root, "car", "packs", "py-sample");
    var program = new MemoryStream(File.ReadAllBytes(Path.Combine(sample, "drive.py")));
    await session.SendFileAsync(program, "drive (1).py", send);
    await Check("a drive.py by itself is sent and runs", () => state.PackInfo.StartsWith("drive-1 2", StringComparison.Ordinal) && state.Versions.StartsWith("py_drive", StringComparison.Ordinal) && state.PushStatus.StartsWith("送信完了", StringComparison.Ordinal), 10);
    var mine = state.InstalledVersions.Single(v => v.IsCurrent && v.Version.Kind == "pack").Version.DirectoryName;
    await session.ActivateAsync(Item("stand-cam-0.1.0")!);
    await Check("back to the camera pack", () => state.PackInfo.StartsWith("stand-cam 0.1.0", StringComparison.Ordinal) && Item(mine)!.IsPrevious);
    await session.SendFileAsync(Zip(Path.Combine(root, "car", "packs", "cam-base"), "cam-base/"), "cam-base.zip", send);
    await Check("a version that is there already is refused, not replaced", () => state.PushStatus.StartsWith("送信できません", StringComparison.Ordinal));
    await session.DeleteVersionAsync(Item("cam-base-0.3.0")!);
    await Check("deleted from the car", () => Item("cam-base-0.3.0") is null && !Directory.Exists(Path.Combine(work, "state", "packs", "cam-base-0.3.0")));
    await session.SendFileAsync(Zip(Path.Combine(root, "car", "packs", "cam-base"), "cam-base/"), "cam-base.zip", send);
    await Check("a packed folder is sent", () => Item("cam-base-0.3.0") is { IsCurrent: false, Version.Verified: true });
    await session.SendFileAsync(new MemoryStream("not a zip"u8.ToArray()), "photo.zip", send);
    await Check("a file that is no ZIP is refused", () => state.PushStatus.Contains("ZIP ファイルとして読めません", StringComparison.Ordinal));
    await session.SendFileAsync(Zip(Path.Combine(root, "car", "packs", "cam-base"), "../../"), "evil.zip", send);
    await Check("paths out of the folder are refused", () => state.PushStatus.StartsWith("送信できません: ZIP ファイルの中のパスが正しくありません", StringComparison.Ordinal) && !File.Exists(Path.Combine(send, "manifest.json")));
    await session.SendFileAsync(new MemoryStream("import no_such_module\n"u8.ToArray()), "broken.py", send);
    await Check("a program with a mistake: told, and the pack before runs on", () => state.PushStatus.Contains("使用できません", StringComparison.Ordinal) && state.PushStatus.Contains("stand-cam-0.1.0", StringComparison.Ordinal) && state.PackInfo.StartsWith("stand-cam 0.1.0", StringComparison.Ordinal), 0);
    await session.SendFileAsync(Zip(Path.Combine(root, "car", "deploy"), ""), "other.zip", send);
    await Check("a ZIP file with something else is refused", () => state.PushStatus.Contains("manifest.json も drive.py も", StringComparison.Ordinal));
    await Check("the camera pack still runs", () => state.PackInfo.StartsWith("stand-cam 0.1.0", StringComparison.Ordinal), 0);

    Console.WriteLine("--- the core is killed and started again while driving");
    session.PadDown(0, 1);
    await Check("driving", Forward);
    car.Signal("KILL");
    car.WaitForExit();
    await Check("the loss is noticed", () => state.Phase == LinkPhase.Reconnecting, 1);
    await Task.Delay(2500);
    car.Start();
    await Check("connected again by itself", () => state.Connected, 8);
    await Check("the cause", () => state.LinkNote.Contains("異常終了し、自動で再起動していました", StringComparison.Ordinal));
    await Check("the settings the car kept", () => state.ManualMaxDrive == 100 && state.PadSteerStrength);
    await Check("the car is in its start-up mode and stands", () => state.IsRecordOnly && car.Stopped);

    Console.WriteLine("--- the car falls silent (frozen) and returns");
    await session.SetModeAsync(DriveMode.Manual);
    car.SetThrottled("50005");
    await Check("under-voltage shown", () => state.Power.Contains("低電圧（現在）", StringComparison.Ordinal));
    car.Signal("STOP");
    await Check("silence ends the connection", () => state.Phase == LinkPhase.Reconnecting, 7);
    await Check("what was known at the loss", () => state.LinkNoteDetail.Contains("低電圧（現在）", StringComparison.Ordinal) && state.LinkNoteDetail.Contains("スマホの Wi-Fi は", StringComparison.Ordinal));
    car.Signal("CONT");
    await Check("connected again, e-stop cleared", () => state.Connected && state.IsManual && !state.EStopActive, 15);
    await Check("the cause", () => state.LinkNote.Contains("車は動作を続け、スマホの Wi-Fi も接続したまま", StringComparison.Ordinal));
    car.SetThrottled("0");

    Console.WriteLine("--- the phone leaves the car's Wi-Fi");
    network.Raise(PcWifiChange.LeftCarNetwork);
    await Check("the connection is over at once", () => Logged("接続が切断されました: スマホの Wi-Fi が"), 0.5);
    await Check("connected again", () => state.Connected, 5);
    await Check("the cause", () => state.LinkNote.Contains("スマホの Wi-Fi が車のネットワークから切断されていました", StringComparison.Ordinal));

    network.NoWay = true;
    network.Raise(PcWifiChange.LeftCarNetwork);
    await Task.Delay(100);
    await Holds("without a network that leads to the car nothing is tried", () => state.Phase == LinkPhase.Reconnecting, 4);
    network.NoWay = false;
    await Check("connected when the Wi-Fi is back", () => state.Connected, 5);

    Console.WriteLine("--- a recording started by hand, and the link is lost");
    state.AutoRecord = false;
    if (state.Recording) session.ToggleRecording();
    session.ToggleRecording();
    await Check("recording, started by hand", () => state.Recording);
    var first = session.RecordingDirectory;
    await Task.Delay(1000);
    network.Raise(PcWifiChange.LeftCarNetwork);
    await Check("after a loss it goes on in another one", () => state.Connected && state.Recording && session.RecordingDirectory != first, 8);
    await session.SuspendAsync();
    await session.ResumeAsync();
    await Check("and after the background", () => state.Connected && state.Recording, 8);
    session.ToggleRecording();
    network.Raise(PcWifiChange.LeftCarNetwork);
    await Task.Delay(300);
    await Check("connected", () => state.Connected, 8);
    await Holds("not after 「収録停止」", () => state.Connected && !state.Recording, 0.5);
    await session.SetModeAsync(DriveMode.Manual);
    state.AutoRecord = true;

    Console.WriteLine("--- a second phone");
    var otherState = new DriveState { Host = "127.0.0.1" };
    var other = new DriveSession(otherState, new Network(), ui.Post, "0.8.0") { DataRoot = data };
    await other.ToggleConnectionAsync();
    await Check("is refused and told why", () => otherState.Phase == LinkPhase.Disconnected && otherState.Log.Any(l => l.Contains("1 台だけ", StringComparison.Ordinal)));
    await Holds("the first one stays connected", () => state.Connected, 1);

    Console.WriteLine("--- auto mode drives on without the phone");
    await session.SetModeAsync(DriveMode.Auto);
    await Check("auto", () => state.IsAuto);
    await session.SuspendAsync();
    await Check("said so", () => Logged("車は自動モードの走行を続けます"));
    await session.ResumeAsync();
    await Check("connected again, still auto", () => state.Connected && state.IsAuto, 5);

    Console.WriteLine("--- over a bad link");
    await session.SetModeAsync(DriveMode.Manual);
    await session.ToggleConnectionAsync();
    var relay = new Relay();
    state.Host = Relay.Host;
    await session.ToggleConnectionAsync();
    await Check("connected at once after 「切断」", () => state.Connected && state.IsManual && !state.EStopActive, 5);

    // 「非常停止」 pressed while the link is interrupted stays, whatever the link caused before and whenever it returns.
    foreach (var (pressAfter, backAfter) in new[] { (1200, 800), (1200, 5500), (300, 1500) })
    {
        session.PadDown(0, 1);
        await Check("driving", Forward);
        relay.Interrupted = true;
        await Task.Delay(pressAfter);
        _ = session.EStopAsync();
        await Task.Delay(backAfter);
        relay.Interrupted = false;
        await Check($"pressed after {pressAfter} ms, link back {backAfter} ms later: stopped", () => state.Connected && state.EStopActive && car.Stopped, 10);
        await Holds("and not cleared by itself", () => state.EStopActive && car.Stopped, 2);
        await session.SetModeAsync(DriveMode.Auto);
        await Holds("auto mode does not drive either", () => state.EStopActive && car.Stopped, 1);
        await session.SetModeAsync(DriveMode.Manual);
        await session.EStopClearAsync();
        await Check("cleared by the user", () => !state.EStopActive && state.EStopText == "非常停止");
    }
    Console.WriteLine("--- the application is ended by the system after such an e-stop, and started again");
    session.PadDown(0, 1);
    await Check("driving", Forward);
    relay.Interrupted = true;
    await Task.Delay(1200);
    _ = session.EStopAsync();
    await Task.Delay(800);
    relay.Interrupted = false;
    await Check("stopped", () => state.Connected && state.EStopActive && car.Stopped, 10);
    await session.SetModeAsync(DriveMode.Auto);
    await session.SuspendAsync();
    var restartedState = new DriveState { Host = Relay.Host, EStopRequested = state.EStopRequested };   // what the application keeps
    var restarted = new DriveSession(restartedState, new Network(), ui.Post, "0.8.0") { DataRoot = data };
    await restarted.ToggleConnectionAsync();
    await Check("connected, the e-stop is shown", () => restartedState.Connected && restartedState.EStopActive && restartedState.EStop.Contains("アプリからの要求", StringComparison.Ordinal), 5);
    await Holds("and the car stands, in auto mode too", () => restartedState.EStopActive && car.Stopped, 3);
    await restarted.SetModeAsync(DriveMode.Manual);
    await restarted.ToggleConnectionAsync();
    await session.ResumeAsync();
    await Check("connected", () => state.Connected, 8);
    await session.EStopClearAsync();

    await session.ToggleConnectionAsync();
    await session.ToggleConnectionAsync();
    await Check("connected", () => state.Connected, 8);
    relay.Interrupted = true;
    await Check("the connection is lost", () => !state.Connected, 8);
    await session.EStopAsync();
    await Check("an e-stop waits to be sent and can be taken back", () => state is { CanClearEStop: true, EStopText: "停止を送信待ち" }, 0);
    await session.EStopClearAsync();
    await Check("taken back", () => state is { CanClearEStop: false, EStopText: "非常停止" }, 0);
    relay.Interrupted = false;
    await Check("connected, no e-stop", () => state.Connected && !state.EStopActive, 8);

    Console.WriteLine("--- no new image");
    await Check("images arrive", () => state.Connected && !state.EStopActive && state.Images > 10, 5);
    var staleBefore = stale;
    relay.Interrupted = true;
    await Check("the old one goes, before the connection is given up", () => stale == staleBefore + 1 && state.Connected, 1.6);
    relay.Interrupted = false;
    var framesBefore = frames;
    await Check("images again", () => state.Connected && frames > framesBefore + 10, 8);

    await session.SetModeAsync(DriveMode.Auto);
    await Check("auto: the car drives", () => !car.Stopped, 8);
    relay.Interrupted = true;
    await Check("lost", () => state.Phase == LinkPhase.Reconnecting, 8);
    await session.EStopAsync();
    await Check("pressed without a connection: waits to be sent", () => state.EStopText == "停止を送信待ち", 0);
    relay.Interrupted = false;
    await Check("sent with the connection: the car stops", () => state.Connected && state.EStopActive && car.Stopped, 10);
    await Holds("and stays", () => state.EStopActive && car.Stopped, 1.5);
    await session.SetModeAsync(DriveMode.Manual);
    await session.EStopClearAsync();

    relay.DelayToPhoneMs = 700;
    await Task.Delay(1500);
    session.PadDown(0, 1);
    await Check("driving on a slow link", Forward, 3);
    session.PadMove(0, 0.9);
    session.PadUp();
    await Check("the stop does not wait for answers", () => car.Stopped, 0.25);
    relay.DelayToPhoneMs = 0;
    await Task.Delay(1500);

    Console.WriteLine("--- the UI thread is stuck while the pad is pressed");
    session.PadDown(0, 1);
    await Check("driving", Forward);
    Thread.Sleep(1500);
    await Check("the car was stopped meanwhile", () => car.Stopped, 0);
    await Holds("and stands until the pad is pressed again", () => car.Stopped, 0.5);
    await Check("said so", () => Logged("アプリの処理が一時的に止まったため"), 0);
    session.PadDown(0, 1);
    await Check("drives on a new press", Forward);
    session.PadUp();
    await session.ToggleConnectionAsync();
    state.Host = "127.0.0.1";
    network.Problem = "試験の例外";
    await session.ToggleConnectionAsync();
    await Check("a Wi-Fi request that fails is told, and the car is tried all the same", () => state.Connected && Logged("試験の例外"), 5);
    network.Problem = null;

    await session.ToggleConnectionAsync();
    state.Host = "255.255.255.255";   // the system refuses this address at once, as one without a route
    var doubts = network.Doubts;
    var unreachable = session.ToggleConnectionAsync();
    await Check("no route: the network is looked for again", () => network.Doubts > doubts + 1, 5);
    await session.ToggleConnectionAsync();
    await unreachable;
    state.Host = "127.0.0.1";
    await session.ToggleConnectionAsync();
    await Check("connected", () => state.Connected);

    Console.WriteLine("--- giving up and disconnecting");
    car.Signal("KILL");
    car.WaitForExit();
    await Check("reconnecting", () => state.Phase == LinkPhase.Reconnecting, 1);
    await Task.Delay(1000);
    var released = network.Releases;
    await session.ToggleConnectionAsync();
    await Check("given up", () => state.Idle && network.Releases == released + 1, 1);
    var connecting = session.ToggleConnectionAsync();
    await Task.Delay(500);
    car.Start();
    await connecting;
    await Check("a car that comes up while connecting is found", () => state.Connected, 1);
    await session.ToggleConnectionAsync();
    await Check("disconnected", () => state.Idle && stale > 0 && !state.DriveSettingsEnabled && state.Mode == "");
    await Holds("and not connected again by itself", () => state.Idle, 3);

    await Check("connections were recorded by themselves, empty ones left out", () => Recordings.List(data) is { Count: >= 3 } all && all.All(r => r.Length is not null && r.Frames > 0), 0);
    foreach (var r in Recordings.List(data))
    {
        Console.WriteLine($"     {r.Name}: {r.Details}");
        Recordings.Delete(r);
    }
    await Check("deleted", () => Recordings.List(data).Count == 0, 0);
    Directory.Delete(data, recursive: true);

    ticking = false;
    await ticker;
    if (failures > 0)
    {
        Console.WriteLine("--- log, newest first");
        foreach (var l in state.Log) Console.WriteLine(l);
        Console.WriteLine("--- car");
        foreach (var l in car.Log) Console.WriteLine(l);
    }
});
Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} checks failed");
return failures == 0 ? 0 : 1;
