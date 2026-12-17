using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RumiCar.Protocol.Control;
using RumiCar.Protocol.Telemetry;
using Xunit;

namespace RumiCar.Protocol.Tests;

/// <summary>
/// CarConnection against a car stand-in that speaks the real wire formats over
/// TCP on 127.0.0.1 (control JSON lines on one port, telemetry frames on the other).
/// </summary>
public class CarConnectionTests
{
    /// <summary>The car side of the two channels; what it answers can be changed while connected.</summary>
    private sealed class FakeCar : IAsyncDisposable
    {
        private readonly TcpListener _control = new(IPAddress.Loopback, 0);
        private readonly TcpListener _telemetry = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Task> _tasks = new();
        private readonly List<TcpClient> _clients = new();
        private readonly int? _clientTimeoutMs;
        private readonly bool _refuseBusy;
        private readonly string _helloExtra;
        private TcpClient? _telemetryClient;

        /// <summary>Completed when the PC has closed the control connection (the car reads end of stream).</summary>
        public readonly TaskCompletionSource ControlClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool AnswerHeartbeats = true;
        public volatile bool AnswerManual = true;     // false: manual commands arrive, their answers do not come back (a slow link)
        public volatile bool Silent;                  // sends nothing at all (the link is gone, the sockets stay open)
        public readonly ConcurrentQueue<long> HeartbeatTimes = new();   // Stopwatch timestamps of received heartbeats
        public readonly ConcurrentQueue<(long Time, int DriveDir, int DrivePwm)> ManualCommands = new();   // ... and of received manual_drive

        /// <param name="helloExtra">More members of the hello result, as JSON text after a comma (core 0.8.0: boot_id, ...).</param>
        public FakeCar(int? clientTimeoutMs = 1000, bool refuseBusy = false, string helloExtra = "")
        {
            _clientTimeoutMs = clientTimeoutMs;
            _refuseBusy = refuseBusy;
            _helloExtra = helloExtra.Length > 0 ? "," + helloExtra : "";
            _control.Start();
            _telemetry.Start();
            _tasks.Add(Task.Run(ControlAcceptAsync));
            _tasks.Add(Task.Run(TelemetryAcceptAsync));
        }

        public int ControlPort => ((IPEndPoint)_control.LocalEndpoint).Port;
        public int TelemetryPort => ((IPEndPoint)_telemetry.LocalEndpoint).Port;

        public void CloseTelemetry() => _telemetryClient?.Close();

        private async Task ControlAcceptAsync()
        {
            using var client = await _control.AcceptTcpClientAsync(_cts.Token);
            lock (_clients) _clients.Add(client);
            var stream = client.GetStream();
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            if (_refuseBusy)
            {
                // As the car answers a second connection: an error line with id 0, then
                // no more sending, and the client's data is read until it closes (at
                // most 500 ms) so that the close does not reset the connection.
                await writer.WriteLineAsync("{\"id\":0,\"ok\":false,\"error\":\"busy: another client is connected\"}");
                client.Client.Shutdown(SocketShutdown.Send);
                var sink = new byte[512];
                using var drain = new CancellationTokenSource(500);
                try
                {
                    while (await stream.ReadAsync(sink, drain.Token) > 0) { }
                }
                catch (Exception) { }
                client.Close();
                return;
            }
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line is null)
                    {
                        ControlClosed.TrySetResult();
                        return;
                    }
                    using var doc = JsonDocument.Parse(line);
                    var id = doc.RootElement.GetProperty("id").GetInt64();
                    var type = doc.RootElement.GetProperty("type").GetString();
                    if (type == RequestType.Heartbeat)
                    {
                        HeartbeatTimes.Enqueue(Stopwatch.GetTimestamp());
                        if (!AnswerHeartbeats) continue;
                    }
                    if (type == RequestType.ManualDrive)
                    {
                        var p = doc.RootElement.GetProperty("params");
                        ManualCommands.Enqueue((Stopwatch.GetTimestamp(), p.GetProperty("drive_dir").GetInt32(), p.GetProperty("drive_pwm").GetInt32()));
                        if (!AnswerManual) continue;
                    }
                    if (Silent) continue;
                    var result = type == RequestType.Hello
                        ? (_clientTimeoutMs is int ms
                            ? $"{{\"car\":\"Fake\",\"core_version\":\"9.9.9\",\"protocol\":3,\"client_timeout_ms\":{ms}{_helloExtra}}}"
                            : "{\"car\":\"Fake\",\"core_version\":\"0.7.0\",\"protocol\":3}")
                        : null;
                    await writer.WriteLineAsync(result is null ? $"{{\"id\":{id},\"ok\":true}}" : $"{{\"id\":{id},\"ok\":true,\"result\":{result}}}");
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
            catch (IOException) { ControlClosed.TrySetResult(); }
        }

        private async Task TelemetryAcceptAsync()
        {
            TcpClient client;
            try { client = await _telemetry.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            _telemetryClient = client;
            lock (_clients) _clients.Add(client);
            var stream = client.GetStream();
            uint seq = 0;
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(50, _cts.Token);   // 20 frames per second, as the car
                    if (Silent) continue;
                    var frame = new TelemetryFrame { Header = new TelemetryHeader { Seq = seq++, Abi = RumiCarApi.Abi, Mode = "manual" }, Jpeg = Array.Empty<byte>() };
                    var bytes = TelemetryFrameCodec.Encode(frame);
                    await stream.WriteAsync(bytes, _cts.Token);
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _control.Stop();
            _telemetry.Stop();
            lock (_clients) foreach (var c in _clients) c.Close();
            foreach (var t in _tasks)
            {
                try { await t; } catch (Exception) { }
            }
            _cts.Dispose();
        }
    }

    private static async Task<(CarConnection Car, TaskCompletionSource<Exception?> Lost)> ConnectAsync(FakeCar fake)
    {
        var car = new CarConnection("127.0.0.1", fake.ControlPort, fake.TelemetryPort);
        var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        car.Disconnected += ex => lost.TrySetResult(ex);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await car.ConnectAsync("test", cts.Token);
        return (car, lost);
    }

    [Fact]
    public void LinkTimeoutComesFromHello()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(4000), CarConnection.LinkTimeoutFromHello(JsonDocument.Parse("{\"client_timeout_ms\":4000}").RootElement));
        // A car that does not tell it (core 0.7.0 and earlier), or a value out of range: the default.
        Assert.Equal(CarConnection.DefaultLinkTimeout, CarConnection.LinkTimeoutFromHello(JsonDocument.Parse("{\"car\":\"RumiCar\"}").RootElement));
        Assert.Equal(CarConnection.DefaultLinkTimeout, CarConnection.LinkTimeoutFromHello(JsonDocument.Parse("{\"client_timeout_ms\":500}").RootElement));
        Assert.Equal(CarConnection.DefaultLinkTimeout, CarConnection.LinkTimeoutFromHello(null));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), CarConnection.DefaultLinkTimeout);
    }

    [Fact]
    public async Task ConnectsAndUsesTheCarsTimeout()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 2000);
        var (car, lost) = await ConnectAsync(fake);
        await using (car)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(2000), car.LinkTimeout);
            Assert.True(car.IsConnected);
            await Task.Delay(1500);
            Assert.False(lost.Task.IsCompleted);
            Assert.True(fake.HeartbeatTimes.Count >= 3, $"heartbeats sent: {fake.HeartbeatTimes.Count}");
        }
        await Task.Delay(200);
        Assert.False(lost.Task.IsCompleted);   // a disconnect asked for is not reported as lost
    }

    [Fact]
    public async Task SilentLinkIsReportedAsLost()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 1000);
        var (car, lost) = await ConnectAsync(fake);
        await using (car)
        {
            await Task.Delay(500);
            var silentFrom = Stopwatch.GetTimestamp();
            fake.Silent = true;   // nothing more from the car, the connection is not closed
            var finished = await Task.WhenAny(lost.Task, Task.Delay(5000));
            Assert.Same(lost.Task, finished);
            var after = Stopwatch.GetElapsedTime(silentFrom);
            Assert.True(after >= TimeSpan.FromMilliseconds(900), $"reported after {after.TotalMilliseconds} ms");
            Assert.True(after < TimeSpan.FromMilliseconds(2000), $"reported after {after.TotalMilliseconds} ms");
            var ex = await lost.Task;
            Assert.IsType<TimeoutException>(ex);
            Assert.Equal(LinkEnd.Silent, car.EndKind);
            Assert.False(car.IsConnected);
            await Assert.ThrowsAnyAsync<Exception>(() => car.RequestAsync(ControlCodec.GetStatus(car.NextId()), CancellationToken.None));
        }
    }

    [Fact]
    public async Task HeartbeatsGoOnAfterOneIsNotAnswered()
    {
        // The link stays up (telemetry flows) while the car leaves heartbeats unanswered for longer than a request waits.
        await using var fake = new FakeCar(clientTimeoutMs: 60000);
        var (car, lost) = await ConnectAsync(fake);
        await using (car)
        {
            var logs = new ConcurrentQueue<string>();
            car.Log += logs.Enqueue;
            static bool Unanswered(string l) => l.StartsWith("heartbeat:", StringComparison.Ordinal) && l.Contains("応答がありません");
            fake.AnswerHeartbeats = false;
            var waitUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (long)(CarConnection.RequestTimeout.TotalSeconds + 3);
            while (!logs.Any(Unanswered) && Stopwatch.GetTimestamp() < waitUntil) await Task.Delay(50);
            Assert.Contains(logs, Unanswered);   // one heartbeat waited out the request timeout
            fake.AnswerHeartbeats = true;
            var resumedFrom = Stopwatch.GetTimestamp();
            // A heartbeat sent just before the answers resumed may still wait out its own timeout.
            await Task.Delay(CarConnection.RequestTimeout + TimeSpan.FromMilliseconds(1500));
            var after = fake.HeartbeatTimes.Count(t => t > resumedFrom);
            Assert.True(after >= 3, $"heartbeats after the unanswered one: {after}");
            Assert.False(lost.Task.IsCompleted);
            Assert.Contains(logs, l => l.Contains("応答が戻りました"));
        }
    }

    [Fact]
    public async Task BusyCarFailsTheConnectionAtOnce()
    {
        await using var fake = new FakeCar(refuseBusy: true);
        var car = new CarConnection("127.0.0.1", fake.ControlPort, fake.TelemetryPort);
        await using (car)
        {
            var started = Stopwatch.GetTimestamp();
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => car.ConnectAsync("test", CancellationToken.None));
            Assert.Contains("busy", ex.Message);
            Assert.Equal(LinkEnd.Refused, car.EndKind);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2), "not after the 5 s request timeout");
        }
    }

    [Fact]
    public async Task ClosedTelemetryEndsTheConnection()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 60000);
        var (car, lost) = await ConnectAsync(fake);
        await using (car)
        {
            await Task.Delay(300);
            fake.CloseTelemetry();
            var finished = await Task.WhenAny(lost.Task, Task.Delay(3000));
            Assert.Same(lost.Task, finished);
            Assert.IsAssignableFrom<IOException>(await lost.Task);
            Assert.Equal(LinkEnd.ClosedByCar, car.EndKind);
        }
    }

    [Fact]
    public async Task AbortEndsTheConnectionAtOnceAsLost()
    {
        // The PC's Wi-Fi has moved to another network: the connection ends now, not after the link timeout.
        await using var fake = new FakeCar(clientTimeoutMs: 60000);
        var (car, lost) = await ConnectAsync(fake);
        await using (car)
        {
            var reports = 0;
            car.Disconnected += _ => Interlocked.Increment(ref reports);
            await Task.Delay(300);
            var reason = new IOException("PC の Wi-Fi が別のネットワーク（Home）に切り替わりました");
            var started = Stopwatch.GetTimestamp();
            car.Abort(reason);
            var finished = await Task.WhenAny(lost.Task, Task.Delay(1000));
            Assert.Same(lost.Task, finished);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(500));
            Assert.Same(reason, await lost.Task);
            Assert.Equal(LinkEnd.Aborted, car.EndKind);
            Assert.False(car.IsConnected);
            var ex = await Assert.ThrowsAnyAsync<IOException>(() => car.RequestAsync(ControlCodec.GetStatus(car.NextId()), CancellationToken.None));
            Assert.Contains("別のネットワーク", ex.Message);
            car.Abort(new IOException("again"));   // already ended: nothing more
            // The sockets are closed: the car sees the control connection end.
            Assert.Same(fake.ControlClosed.Task, await Task.WhenAny(fake.ControlClosed.Task, Task.Delay(2000)));
            await Task.Delay(100);
            Assert.Equal(1, reports);
        }
    }

    [Fact]
    public async Task HelloTellsTheCarsRun()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 60000,
            helloExtra: "\"boot_id\":\"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0\",\"instance_id\":\"00112233aabbccdd\",\"previous_exit\":\"unclean\",\"wifi_ssid\":\"RumiCar\"");
        var (car, _) = await ConnectAsync(fake);
        await using (car)
        {
            var run = Link.CarRun.FromHello(car.HelloResult);
            Assert.NotNull(run);
            Assert.Equal("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", run!.BootId);
            Assert.Equal("00112233aabbccdd", run.InstanceId);
            Assert.Equal("unclean", run.PreviousExit);
            Assert.Equal("RumiCar", CarConnection.GetString(car.HelloResult, "wifi_ssid"));
        }
        // A car of 0.7.x: no run.
        await using var old = new FakeCar(clientTimeoutMs: null);
        var (oldCar, _) = await ConnectAsync(old);
        await using (oldCar) Assert.Null(Link.CarRun.FromHello(oldCar.HelloResult));
    }

    // --- manual commands (ManualSender) ---------------------------------------------------

    private static readonly (int, int, int, int) Stopped = (RumiCarApi.Center, 0, RumiCarApi.Free, 0);
    private static (int, int, int, int) Forward(int pwm) => (RumiCarApi.Center, 0, RumiCarApi.Forward, pwm);

    private static async Task<bool> WaitForAsync(Func<bool> condition, int ms)
    {
        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms / 1000;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > until) return false;
            await Task.Delay(5);
        }
        return true;
    }

    [Fact]
    public async Task LessDriveDoesNotWaitForTheAnswerToTheCommandBefore()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 60000);
        var (car, _) = await ConnectAsync(fake);
        using var sender = new ManualSender();
        await using (car)
        {
            fake.AnswerManual = false;
            Assert.True(sender.IsDue(Forward(100)));
            var first = sender.SendAsync(car, Forward(100));
            Assert.False(sender.IsDue(Forward(100)));                                  // sent already
            Assert.False(sender.IsDue(Forward(150)));                                  // more drive waits for the answer
            Assert.False(sender.IsDue((RumiCarApi.Left, 255, RumiCarApi.Forward, 100)));   // and so does the steering
            Assert.True(sender.IsDue(Forward(60)));
            Assert.True(sender.IsDue((RumiCarApi.Center, 0, RumiCarApi.Reverse, 100)));
            Assert.True(sender.IsDue(Stopped));
            var stop = sender.SendAsync(car, Stopped);
            Assert.True(await WaitForAsync(() => fake.ManualCommands.Count == 2, 1000), "the stop reaches the car");
            Assert.Equal(new[] { (RumiCarApi.Forward, 100), (RumiCarApi.Free, 0) }, fake.ManualCommands.Select(c => (c.DriveDir, c.DrivePwm)).ToArray());
            Assert.False(first.IsCompleted);   // neither has been answered
            Assert.False(stop.IsCompleted);
        }
    }

    [Fact]
    public async Task TheCarIsStoppedWhenTheTicksStop()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 60000);
        var (car, _) = await ConnectAsync(fake);
        using var sender = new ManualSender();
        await using (car)
        {
            sender.Tick();
            Assert.True(await sender.SendAsync(car, Forward(100)));
            for (var i = 0; i < 24; i++)   // longer than the limit
            {
                await Task.Delay(50);
                Assert.False(sender.Tick());
            }
            Assert.Single(fake.ManualCommands);   // driven on as long as the ticks come
            Assert.False(sender.IsDue(Forward(100)));

            var lastTick = Stopwatch.GetTimestamp();
            sender.Tick();
            Assert.True(await WaitForAsync(() => fake.ManualCommands.Count == 2, 3000), "the watch stops the car");
            var (time, direction, pwm) = fake.ManualCommands.Last();
            Assert.Equal((RumiCarApi.Free, 0), (direction, pwm));
            Assert.True(Stopwatch.GetElapsedTime(lastTick, time) >= ManualSender.StallLimit, "not before the limit");
            Assert.Contains(fake.HeartbeatTimes, t => Stopwatch.GetElapsedTime(lastTick, t) > TimeSpan.FromMilliseconds(200));   // these alone would have kept it driving

            Assert.True(sender.Tick());    // told once: the inputs start from stopped
            Assert.False(sender.Tick());
            Assert.True(sender.IsDue(Stopped));
        }
    }

    [Fact]
    public async Task TheWatchLeavesACarAloneThatIsNotDrivenByHand()
    {
        await using var fake = new FakeCar(clientTimeoutMs: 60000);
        var (car, _) = await ConnectAsync(fake);
        using var stopped = new ManualSender();
        using var otherMode = new ManualSender();
        await using (car)
        {
            await stopped.SendAsync(car, Forward(100));
            await stopped.SendAsync(car, Stopped);
            await otherMode.SendAsync(car, Forward(100));
            otherMode.Restart();   // manual mode left: the car has dropped the command
            await Task.Delay(ManualSender.StallLimit + TimeSpan.FromMilliseconds(500));
            Assert.Equal(3, fake.ManualCommands.Count);
            Assert.False(stopped.Tick());
            Assert.False(otherMode.Tick());
        }
    }
}
