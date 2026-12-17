using System.Diagnostics;

namespace RumiCar.Protocol.Control;

/// <summary>
/// Sends the manual command to the car whenever it changes (docs 6.2), and
/// stops the car when the UI thread is stuck: the heartbeats go on without that
/// thread, so the car would keep driving on the last command although a
/// released key or pad goes unnoticed.
///
/// All members are for the UI thread; only the watch runs on a thread of its own.
/// </summary>
public sealed class ManualSender : IDisposable
{
    /// <summary>While the car is driven by hand and <see cref="Tick"/> has not been called for this long, the car is stopped without it.</summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromMilliseconds(800);

    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(100);

    private (int Steer, int SteerPwm, int DriveDir, int DrivePwm)? _sent;   // the last one sent; null = send the next one in any case
    private int _waiting;                        // commands without an answer yet

    // Shared with the watch.
    private readonly Timer _watch;
    private long _lastTick = Stopwatch.GetTimestamp();
    private volatile CarConnection? _driven;     // the car that has a manual command to move
    private volatile bool _stalled;

    public ManualSender() => _watch = new Timer(_ => StopWhenStalled(), null, WatchInterval, WatchInterval);

    /// <summary>A command refused by the car or not sent.</summary>
    public event Action<string>? Log;

    /// <summary>
    /// To be called every 50 ms and after every input, before the inputs are
    /// read.  True when the watch has stopped the car since the last call: the
    /// inputs have to start from stopped.
    /// </summary>
    public bool Tick()
    {
        Volatile.Write(ref _lastTick, Stopwatch.GetTimestamp());
        if (!_stalled) return false;
        _stalled = false;
        _sent = null;
        return true;
    }

    /// <summary>The car has dropped the manual command (another mode, e-stop cleared): the next one is sent in any case.</summary>
    public void Restart()
    {
        _sent = null;
        _driven = null;
    }

    /// <summary>
    /// Whether the command is to be sent now.  One at a time, so that a slow
    /// link is not flooded; but less drive, above all the stop, and another
    /// direction never wait for the answer to the command before.
    /// </summary>
    public bool IsDue((int Steer, int SteerPwm, int DriveDir, int DrivePwm) c) =>
        _sent != c && (_waiting == 0 || _sent is not { } sent || c.DrivePwm < sent.DrivePwm || c.DriveDir != sent.DriveDir);

    /// <summary>Sends the command and waits for the answer.  False when it did not get through.</summary>
    public async Task<bool> SendAsync(CarConnection car, (int Steer, int SteerPwm, int DriveDir, int DrivePwm) c)
    {
        _sent = c;   // a refused command is not sent again until it changes
        _driven = c.DrivePwm > 0 ? car : null;
        _waiting++;
        try
        {
            var r = await car.RequestAsync(ControlCodec.ManualDrive(car.NextId(), c.Steer, c.SteerPwm, c.DriveDir, c.DrivePwm), CancellationToken.None);
            if (!r.Ok) Log?.Invoke("手動操作: 拒否 (" + r.Error + ")");
            return true;
        }
        catch (Exception ex)
        {
            // While connected, the command is sent again on the next tick; a lost
            // connection is handled by the reconnection (the command starts from stopped).
            if (!car.IsConnected) return false;
            Log?.Invoke("手動操作の送信失敗: " + ex.Message);
            _sent = null;
            return false;
        }
        finally
        {
            _waiting--;
        }
    }

    // Timer thread.
    private void StopWhenStalled()
    {
        if (_driven is not { } car || Stopwatch.GetElapsedTime(Volatile.Read(ref _lastTick)) < StallLimit) return;
        _stalled = true;
        _driven = null;
        _ = SendStopAsync(car);
    }

    private static async Task SendStopAsync(CarConnection car)
    {
        try
        {
            await car.RequestAsync(ControlCodec.ManualDrive(car.NextId(), RumiCarApi.Center, 0, RumiCarApi.Free, 0), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection has ended: the car stops by itself.
        }
    }

    public void Dispose() => _watch.Dispose();
}
