using System.Collections.Concurrent;
using System.Diagnostics;
using RumiCar.Mobile.Core;
using RumiCar.Protocol.Link;

namespace RumiCar.Mobile.Core.Tests;

/// <summary>The UI thread of the tests: continuations and posted actions run on one thread, in order.</summary>
internal sealed class UiThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state)
    {
        try { _queue.Add((d, state)); }
        catch (InvalidOperationException) { }   // the test has ended
    }

    public void Post(Action action) => Post(_ => action(), null);

    public void Run(Func<Task> main)
    {
        SetSynchronizationContext(this);
        var task = main();
        task.ContinueWith(_ => _queue.CompleteAdding(), TaskScheduler.Default);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
        task.GetAwaiter().GetResult();
    }
}

/// <summary>rumicar-core of the car stand as a process that can be stopped, frozen and killed.</summary>
internal sealed class Car(string work, string repository) : IDisposable
{
    private Process? _core;
    private readonly ConcurrentQueue<string> _log = new();

    public IEnumerable<string> Log => _log;

    public void Start()
    {
        // Only on 127.0.0.1: the relay has the other address.
        var config = Path.Combine(work, "core-test.json");
        File.WriteAllText(config, File.ReadAllText(Path.Combine(work, "core.json")).Replace("\"0.0.0.0\"", "\"127.0.0.1\""));
        var info = new ProcessStartInfo(Path.Combine(work, "core", "rumicar-core-stand"), config)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["RUMICAR_STAND_IMAGE"] = Path.Combine(repository, "car", "tests", "data", "vision", "frame.ppm") },
        };
        _core = Process.Start(info)!;
        _core.OutputDataReceived += (_, e) => { if (e.Data is not null) _log.Enqueue(e.Data); };
        _core.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log.Enqueue(e.Data); };
        _core.BeginOutputReadLine();
        _core.BeginErrorReadLine();
    }

    public void Signal(string name)
    {
        using var kill = Process.Start("kill", [$"-{name}", _core!.Id.ToString()])!;
        kill.WaitForExit();
    }

    public void WaitForExit() => _core!.WaitForExit();

    /// <summary>The duty (0..1) on the motor driver's two drive inputs, as rumicar-core wrote it to the PWM files.</summary>
    public (double Forward, double Reverse) Drive => (Duty(0), Duty(1));

    private double Duty(int channel)
    {
        var dir = Path.Combine(work, "pwmchip", "pwm" + channel);
        for (var i = 0; i < 500; i++)
        {
            // The core rewrites the files in place: an empty read is a write in progress.
            if (long.TryParse(File.ReadAllText(Path.Combine(dir, "duty_cycle")), out var duty)
                && long.TryParse(File.ReadAllText(Path.Combine(dir, "period")), out var period) && period > 0) return duty / (double)period;
            Thread.Sleep(1);
        }
        throw new IOException("cannot read the PWM files");
    }

    /// <summary>Braking = both inputs on; a stopped motor = both the same.</summary>
    public bool Stopped { get { var (f, r) = Drive; return Math.Abs(f - r) < 0.001; } }

    public void SetThrottled(string hex) => File.WriteAllText(Path.Combine(work, "throttled"), hex + "\n");

    public void Dispose()
    {
        if (_core is null || _core.HasExited) return;
        Signal("CONT");
        Signal("TERM");
        if (!_core.WaitForExit(5000)) _core.Kill();
    }
}

/// <summary>The phone's Wi-Fi: always on the car's network, with a record of what was asked.</summary>
internal sealed class Network : ICarNetwork
{
    public bool Watched => true;
    public event Action<PcWifiEvent>? Changed;
    public int Joins, Releases, Doubts;
    public string LastSsid = "";
    public string? Problem;
    public bool NoWay;

    public Task<NetworkJoin> JoinAsync(string ssid, string host, bool mayAsk, CancellationToken ct)
    {
        Joins++;
        if (Problem is not null) throw new InvalidOperationException(Problem);
        LastSsid = ssid;
        return Task.FromResult(NoWay ? new NetworkJoin(false, "", NoWay: true) : new NetworkJoin(true, ""));
    }

    public void Doubt() => Doubts++;
    public void Release() => Releases++;
    public void Raise(PcWifiChange change) => Changed?.Invoke(new PcWifiEvent(DateTime.Now, change, LastSsid, ""));
}
