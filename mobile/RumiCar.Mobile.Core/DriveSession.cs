using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using RumiCar.Protocol;
using RumiCar.Protocol.Control;
using RumiCar.Protocol.Link;
using RumiCar.Protocol.Packs;
using RumiCar.Protocol.Recording;
using RumiCar.Protocol.Telemetry;

namespace RumiCar.Mobile.Core;

/// <summary>
/// The drive manager's work without its screens: the connection to the car and
/// its recovery, the modes, the emergency stop, manual driving and the drive
/// settings.  The behaviour is that of the PC's drive manager (docs 5.1, 5.2,
/// 6.2); what a phone adds is the Wi-Fi (<see cref="ICarNetwork"/>) and the
/// application going to the background (<see cref="SuspendAsync"/>).
///
/// Everything here runs on the UI thread: the caller calls from it, the
/// callbacks of the connection come through <c>post</c>, and
/// <see cref="Tick"/> is called every <see cref="TickInterval"/>.
/// </summary>
public sealed class DriveSession
{
    public const string ClientName = "RumiCarDriveManager Mobile";

    /// <summary>How often <see cref="Tick"/> is to be called.</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);
    /// <summary>After a loss: an attempt every 2 s until connected or given up by the user.</summary>
    public static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(2);
    /// <summary>The first connection: how long the car is tried (its Wi-Fi may have just been joined and have no address yet).</summary>
    public static readonly TimeSpan FirstConnectWindow = TimeSpan.FromSeconds(12);
    /// <summary>A changed setting is sent this long after the last move of its control.</summary>
    public static readonly TimeSpan SettingsDelay = TimeSpan.FromMilliseconds(300);
    /// <summary>While reconnecting, the system is asked to join the car's network at most this often (it may show a dialog).</summary>
    public static readonly TimeSpan JoinInterval = TimeSpan.FromSeconds(15);

    /// <summary>The first connection: a car that still holds an earlier connection is tried again for this long.</summary>
    private static readonly TimeSpan BusyWindow = TimeSpan.FromSeconds(3);
    /// <summary>While the car is driven by hand and <see cref="Tick"/> has not come for this long, the car is stopped without it.</summary>
    private static readonly TimeSpan StallLimit = TimeSpan.FromMilliseconds(800);

    private readonly ICarNetwork _network;
    private readonly Action<Action> _post;
    private readonly string _appVersion;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly LinkMonitor _monitor = new() { DeviceWifi = "スマホの Wi-Fi" };
    private readonly ManualInput _manual = new();
    private readonly Overlay _overlay = new();

    private CarConnection? _car;
    private CancellationTokenSource? _connecting;   // set while connecting or reconnecting
    private bool _suspended;
    private bool _resume;                           // was in use when the application went to the background
    private string? _lastConnectFailure;            // a failure repeated by the next attempts is logged once
    private string? _lastJoinMessage;
    private TimeSpan? _lastJoinAsked;
    private DateTime _lostAt;

    private bool _closing;                          // the connection is being closed

    private bool _manualMode;
    private (int Steer, int SteerPwm, int DriveDir, int DrivePwm)? _manualSent;   // the last one sent; null = send the next command in any case
    private int _manualWaiting;                     // manual commands without an answer yet
    private bool _autoClearing;

    private string _estopReason = "";

    // Read by the stall watch on its own thread.
    private readonly Timer _stallWatch;
    private long _lastTick = Stopwatch.GetTimestamp();
    private volatile CarConnection? _drivenByHand;  // the car that has a manual command to move
    private volatile bool _stalled;

    private bool _applyingSettings;
    private bool _pendingManualMax, _pendingAutoLimit, _pendingManualAccel, _pendingPadSteer;
    private TimeSpan? _settingsDue;

    // Recording runs on the telemetry thread, so that every frame is written also when the screen falls behind.
    private readonly object _writerLock = new();
    private SessionWriter? _writer;
    private JsonElement? _lastStatus;

    // What list_versions last said is current and previous (directory names), for the activation planner.
    private string _currentLogic = "", _currentPack = "", _previousLogic = "", _previousPack = "";
    private static readonly TimeSpan FramesLagBehind = TimeSpan.FromSeconds(1);
    private TimeSpan _toldAt;                       // the last status or e-stop from the control channel

    private uint _lastThrottled;
    private bool _abiWarned;

    // Only the newest frame is shown; frames are dropped from the screen when the UI falls behind.
    private readonly object _frameLock = new();
    private TelemetryFrame? _latestFrame;
    private TelemetryFrame? _latestImage;           // the newest with an image: not every frame has one
    private bool _renderQueued;
    private int _framesReceived, _imagesReceived;

    // An image that stays although no other follows (the camera has stopped, the link is interrupted) would look like what the car sees now.
    private static readonly TimeSpan ImageIsOld = TimeSpan.FromSeconds(1);
    private TimeSpan? _shownAt;                     // null = no image is shown

    /// <param name="post">Runs an action on the UI thread, later and in order.</param>
    /// <param name="appVersion">This application's version, X.Y.Z or X.Y.Z+g&lt;commit&gt;.</param>
    public DriveSession(DriveState state, ICarNetwork network, Action<Action> post, string appVersion)
    {
        State = state;
        _network = network;
        _post = post;
        _appVersion = appVersion;
        _network.Changed += e => _post(() => OnNetwork(e));
        _manual.MaxDrive = State.ManualMaxDrive;
        _manual.PadSteerStrength = State.PadSteerStrength;
        State.PropertyChanged += (_, e) => OnStateChanged(e.PropertyName);
        _stallWatch = new Timer(_ => StopWhenStalled(), null, 100, 100);
    }

    public DriveState State { get; }

    /// <summary>What to check on this system when the car cannot be reached, added to the log after a failed first connection ("" = nothing).</summary>
    public string ConnectHint { get; init; } = "";

    /// <summary>The folder for the recordings (its "sessions" folder, docs 6.3).</summary>
    public required string DataRoot { get; init; }

    /// <summary>The folder being recorded into, null when not recording.</summary>
    public string? RecordingDirectory => _writer?.Directory;

    /// <summary>A recording has begun or ended: the list of recordings has changed (UI thread).</summary>
    public event Action? RecordingsChanged;

    /// <summary>An image to show: its frame, and the boxes to draw over it (UI thread).</summary>
    public event Action<TelemetryFrame, IReadOnlyList<OverlayBox>>? FrameReady;

    /// <summary>The connection ended, or no other image has followed: the last one is old (UI thread).</summary>
    public event Action? ImageStale;

    /// <summary>The marker on the pad, −1..+1 each (x to the right, y up); null while the pad does not drive (UI thread).</summary>
    public event Action<(double X, double Y)?>? PadMarkerChanged;
    private (double X, double Y)? _padMarker;

    // --- connection -------------------------------------------------------------------------

    /// <summary>The one connection button: 「接続」, 「中止」 while connecting, 「切断」.</summary>
    public async Task ToggleConnectionAsync()
    {
        if (_connecting is not null)
        {
            State.AddLog(State.Phase == LinkPhase.Reconnecting ? "自動再接続を中止しました" : "接続を中止しました");
            _connecting.Cancel();
            return;
        }
        if (_closing) return;   // pressed twice
        if (_car is not null)
        {
            await CloseAsync();
            if (_car is null && _connecting is null) SetIdle();
            return;
        }
        await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        using var cts = new CancellationTokenSource();
        _connecting = cts;
        State.Phase = LinkPhase.Connecting;
        State.ConnectionState = "接続中…";
        _lastJoinAsked = null;
        _lastJoinMessage = null;
        _lastConnectFailure = null;
        try
        {
            var way = await JoinNetworkAsync(cts.Token);
            var start = _clock.Elapsed;   // the time for the car, after the system's dialog
            while (true)
            {
                var (connected, again) = way ? await TryConnectAsync(reconnecting: false, cts.Token) : (false, FirstConnectWindow);
                if (connected) return;
                if (_clock.Elapsed - start >= again) break;
                await Task.Delay(1000, cts.Token);
                way = await JoinNetworkAsync(cts.Token);   // at once when nothing has changed
            }
            State.AddLog("車に接続できませんでした。車の電源と、スマホの Wi-Fi が車のアクセスポイント（" + State.Ssid + "）につながっているかを確認してください" + ConnectHint);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_connecting, cts)) _connecting = null;
            if (_car is null && _connecting is null) SetIdle();
        }
    }

    /// <summary>Back to 「切断」: nothing is tried any more, and the phone may return to its usual Wi-Fi.</summary>
    private void SetIdle()
    {
        State.Phase = LinkPhase.Disconnected;
        State.ConnectionState = "切断";
        _monitor.Reset();   // a loss without a reconnection keeps the note made at the loss
        _keepRecording = false;
        if (!_suspended) _network.Release();
    }

    /// <summary>False when there is no network that could lead to the car.</summary>
    private async Task<bool> JoinNetworkAsync(CancellationToken ct)
    {
        _monitor.PcWifiWatched = false;
        if (!State.JoinWifi) return true;
        var mayAsk = _lastJoinAsked is not TimeSpan last || _clock.Elapsed - last >= JoinInterval;
        NetworkJoin join;
        try
        {
            join = await _network.JoinAsync(State.Ssid.Trim(), State.Host.Trim(), mayAsk, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever the system objects to: the car may still be reachable over the Wi-Fi the phone is on.
            join = new NetworkJoin(false, "車の Wi-Fi への接続を要求できません: " + ex.Message);
        }
        if (mayAsk && !join.Ready) _lastJoinAsked = _clock.Elapsed;
        ct.ThrowIfCancellationRequested();
        _monitor.PcWifiWatched = _network.Watched;
        if (join.Message.Length > 0 && join.Message != _lastJoinMessage) State.AddLog(join.Message);
        _lastJoinMessage = join.Message;
        return !join.NoWay;
    }

    /// <summary>One attempt.  Again: how long after the start another one is worth it (not when the car has answered and refused).</summary>
    private async Task<(bool Connected, TimeSpan Again)> TryConnectAsync(bool reconnecting, CancellationToken ct)
    {
        var car = new CarConnection(State.Host.Trim());
        car.Log += line => _post(() => State.AddLog(line));
        car.EventReceived += evt => _post(() =>
        {
            if (!ReferenceEquals(car, _car)) return;
            try { OnCarEvent(evt); }
            catch (InvalidOperationException ex) { State.AddLog("車からのデータを読めません: " + ex.Message); }   // a value of another type
        });
        car.FrameReceived += frame => OnFrameReceived(car, frame);
        car.Disconnected += ex => _post(() => OnDisconnected(car, ex));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await car.ConnectAsync(ClientName, timeout.Token);
            ct.ThrowIfCancellationRequested();
            if (!car.IsConnected) throw new IOException("接続直後に切断されました");
        }
        catch (Exception ex)
        {
            await car.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            var message = ex is OperationCanceledException ? "時間内に応答がありません" : ex.Message;
            if (ex is SocketException { SocketErrorCode: not SocketError.ConnectionRefused }) _network.Doubt();   // refused: something answered
            var busy = ex.Message.Contains("busy", StringComparison.Ordinal);
            var otherProtocol = ex.Message.Contains("unsupported protocol version", StringComparison.Ordinal);
            if (message != _lastConnectFailure)
            {
                State.AddLog((reconnecting ? "再接続できません: " : "接続できません: ") + message);
                if (otherProtocol)
                    State.AddLog($"車の本体とこのアプリ（{_appVersion}、制御の通信 protocol {ControlProtocol.Version}）の版が対応していません。同じ Release の SD カードイメージ（または .deb）とアプリを使用してください");
                if (busy)
                    State.AddLog(reconnecting
                        ? $"車は前の接続をまだ閉じていません（受信が途絶えた接続は車が {car.LinkTimeout.TotalSeconds:F0} 秒ほどで閉じます）。再接続を続けます"
                        : "車はほかの接続（PC の走行管理など）を使用中です。車に接続できるのは 1 台だけです");
            }
            _lastConnectFailure = message;
            return (false, busy ? BusyWindow : ex is SocketException or OperationCanceledException or TimeoutException ? FirstConnectWindow : TimeSpan.Zero);
        }

        _lastConnectFailure = null;
        _car = car;
        if (!reconnecting) _monitor.Connected(car.HelloResult);
        Interlocked.Exchange(ref _framesReceived, 0);
        Interlocked.Exchange(ref _imagesReceived, 0);
        State.Frames = 0;
        State.Images = 0;
        _lastThrottled = 0;
        _abiWarned = false;
        _connecting = null;
        _lastStatus = null;
        State.Phase = LinkPhase.Connected;
        State.ConnectionState = "接続済み";
        if (State.AutoRecord || _keepRecording) StartRecording();
        await AfterConnectAsync(car, reconnecting);
        return (true, TimeSpan.Zero);
    }

    /// <summary>What is asked of the car once connected.  The connection itself is watched by CarConnection: when it is lost meanwhile, OnDisconnected follows.</summary>
    private async Task AfterConnectAsync(CarConnection car, bool reconnecting)
    {
        try
        {
            // Before anything else: an emergency stop pressed while the car could not be reached.
            if (State.EStopRequested) await SendEStopAsync();
            var name = CarConnection.GetString(car.HelloResult, "car") ?? "?";
            var core = CarConnection.GetString(car.HelloResult, "core_version") ?? "?";
            State.Car = $"{name}（本体 {core}）";
            State.AddLog($"車両 {name}, 本体 {core}, このアプリ {_appVersion}");
            if (core != "?" && !ProductVersion.SameRelease(core, _appVersion))
                State.AddLog($"警告：車の本体（{core}）とこのアプリ（{_appVersion}）の版が異なります。同じ Release の SD カードイメージ（または .deb）とアプリを使用してください");
            if (CarConnection.GetString(car.HelloResult, "wifi_ssid") is { Length: > 0 } ssid && ssid != State.Ssid.Trim())
                State.AddLog($"車のアクセスポイントの名前は {ssid} です（設定は {State.Ssid.Trim()}）");
            var status = await car.RequestAsync(ControlCodec.GetStatus(car.NextId()), CancellationToken.None);
            if (!ReferenceEquals(car, _car)) return;
            if (!status.Ok || status.Result is not JsonElement result)
            {
                State.AddLog("状態取得: 拒否 (" + status.Error + ")");
                return;
            }
            ApplyStatus(result);
            try
            {
                lock (_writerLock) _writer?.UpdateInfo(SessionDescription());   // started before the status was known
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                State.AddLog("収録の説明を書けません: " + ex.Message);   // a full phone: the connection goes on
            }
            if (reconnecting)
            {
                var throttled = result.TryGetProperty("throttled", out var th) && th.TryGetUInt32(out var flags) ? flags : 0u;
                if (_monitor.Reconnected(car.HelloResult, throttled, DateTime.Now) is Diagnosis final) ShowDiagnosis(final, isFinal: true);
            }
            if (result.TryGetProperty("estop", out var es) && es.ValueKind == JsonValueKind.True)
                await ClearCommunicationEStopAsync(CarConnection.GetString(result, "estop_reason") ?? "");
            await RefreshVersionsAsync();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(car, _car)) State.AddLog("接続後の状態取得に失敗: " + ex.Message);
        }
    }

    /// <summary>Closes the connection and puts the controls back to "not connected".</summary>
    private async Task CloseAsync()
    {
        StopRecording();
        _closing = true;
        var car = _car;
        _car = null;
        _drivenByHand = null;
        SetManualMode(false);
        State.Mode = "";
        State.EStopActive = false;
        State.EStop = "-";
        State.InstalledVersions.Clear();
        _estopReason = "";
        _settingsDue = null;
        _pendingManualMax = _pendingAutoLimit = _pendingManualAccel = _pendingPadSteer = false;
        State.DriveSettingsEnabled = false;
        State.DriveSettingsNote = "接続時に車の設定値を取得します";
        lock (_frameLock) _latestFrame = _latestImage = null;
        ImageStale?.Invoke();
        try
        {
            if (car is not null) await car.DisposeAsync();
        }
        finally
        {
            _closing = false;
        }
    }

    private void OnDisconnected(CarConnection source, Exception? ex)
    {
        if (!ReferenceEquals(source, _car)) return;   // closed by the user, or never became the connection
        var message = ex?.Message ?? "車両側から接続が切断されました";
        State.AddLog(ex is null ? message : "接続が切断されました: " + message);
        // The loss began with the last data received (a silent link is found only after the link timeout).
        _lostAt = DateTime.Now - source.SinceLastReceived;
        ShowDiagnosis(_monitor.Lost(_lostAt, source.EndKind, message), isFinal: false);
        _ = LostAsync();
    }

    private async Task LostAsync()
    {
        var cts = new CancellationTokenSource();
        _connecting = cts;   // set first: the button offers 「中止」 from now on
        State.Phase = LinkPhase.Reconnecting;
        State.ConnectionState = "再接続待ち…";
        await CloseAsync();
        await ReconnectLoopAsync(cts, "自動で再接続します");
    }

    private async Task ReconnectLoopAsync(CancellationTokenSource cts, string announcement)
    {
        State.AddLog($"{announcement}（{ReconnectInterval.TotalSeconds:F0} 秒ごと。やめるときは「中止」）");
        _lastConnectFailure = null;
        _lastJoinMessage = null;
        _lastJoinAsked = null;
        var attempt = 0;
        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                attempt++;
                State.ConnectionState = $"再接続中…（{attempt} 回目）";
                if (await JoinNetworkAsync(cts.Token) && (await TryConnectAsync(reconnecting: true, cts.Token)).Connected)
                {
                    State.AddLog($"再接続しました（{attempt} 回目）");
                    return;
                }
                State.ConnectionState = "再接続待ち…";
                await Task.Delay(ReconnectInterval, cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_connecting, cts)) _connecting = null;
            if (_car is null && _connecting is null && !_resume) SetIdle();
            cts.Dispose();
        }
    }

    // --- the application goes to the background and comes back --------------------------------

    /// <summary>
    /// The application is no longer in front but still visible or about to leave
    /// (a call, the app switcher, a dialog of the system): manual driving stops.
    /// </summary>
    public void Deactivated() => StopManual("アプリが前面でなくなったため停止");

    /// <summary>
    /// The application goes to the background.  The system stops its work there
    /// (the heartbeats would end at any moment), so the connection is closed in
    /// an orderly way; in manual mode the car brakes at that.  A car in auto mode
    /// drives on, as without any connection.
    /// </summary>
    public async Task SuspendAsync()
    {
        if (_suspended) return;
        _suspended = true;
        _suspendedAt = _clock.Elapsed;
        _resume = _car is not null || State.Phase == LinkPhase.Reconnecting;
        var auto = State.IsAuto;
        _connecting?.Cancel();
        if (_car is null) return;
        State.AddLog("アプリがバックグラウンドに移ったため、車との接続を閉じます（戻ると再接続します）"
                     + (auto ? "。車は自動モードの走行を続けます" : ""));
        State.Phase = LinkPhase.Reconnecting;
        State.ConnectionState = "休止中";
        await CloseAsync();
    }

    /// <summary>The application is back in front: a connection closed by <see cref="SuspendAsync"/> is made again.</summary>
    public async Task ResumeAsync()
    {
        if (!_suspended) return;
        _suspended = false;
        if (_clock.Elapsed - _suspendedAt > KeepRecordingFor) _keepRecording = false;
        var resume = _resume;
        _resume = false;
        if (_car is not null || _connecting is not null && !_connecting.IsCancellationRequested) return;
        if (!resume)
        {
            if (_connecting is null) SetIdle();
            return;
        }
        var cts = new CancellationTokenSource();
        _connecting = cts;
        State.Phase = LinkPhase.Reconnecting;
        await ReconnectLoopAsync(cts, "アプリに戻ったため再接続します");
    }

    // --- the phone's Wi-Fi ----------------------------------------------------------------------

    private void OnNetwork(PcWifiEvent e)
    {
        if (_car is null && _connecting is null) return;
        _monitor.OnPcWifi(e);
        switch (e.Change)
        {
            case PcWifiChange.LeftCarNetwork:
                State.AddLog($"スマホの Wi-Fi が車のネットワーク（{e.Network}）から切断されました");
                // Without the car's network nothing comes any more: the connection is over now, not after the link timeout.
                _car?.Abort(new IOException($"スマホの Wi-Fi が車のネットワーク（{e.Network}）から切断されました"));
                break;
            case PcWifiChange.BackOnCarNetwork:
                State.AddLog($"スマホの Wi-Fi が車のネットワーク（{e.Network}）に接続しました");
                break;
        }
    }

    private void ShowDiagnosis(Diagnosis d, bool isFinal)
    {
        State.LinkNote = $"{_lostAt:HH:mm:ss} {d.Headline}" + (isFinal ? "" : "（原因は再接続のときに判定します）");
        State.LinkNoteDetail = string.Join("\n", d.Details);
        foreach (var line in d.Details.Reverse()) State.AddLog("  " + line);   // the log shows the newest line first
        State.AddLog((isFinal ? "通信断の診断: " : "通信断: ") + d.Headline);
    }

    // --- incoming data ----------------------------------------------------------------------------

    private void OnCarEvent(ControlEvent evt)
    {
        switch (evt.Event)
        {
            case "status":
                if (evt.Data is JsonElement data) ApplyStatus(data);
                break;
            case "estop":
            {
                var active = IsTrue(evt.Data, "active");
                var reason = CarConnection.GetString(evt.Data, "reason") ?? "";
                ShowEStop(active, reason);
                State.AddLog(active ? "非常停止 作動: " + Words.EStopReason(reason) : "非常停止 解除");
                // The event got through, so the car is reachable again: an e-stop the link caused is cleared.
                if (active) _ = ClearCommunicationEStopAsync(reason);
                break;
            }
            case "activation":
                State.AddLog(IsTrue(evt.Data, "ok")
                    ? "切り替え完了: " + CarConnection.GetString(evt.Data, "logic_dir") + " / " + CarConnection.GetString(evt.Data, "pack_dir")
                    : "切り替え失敗（現行版を継続）: " + CarConnection.GetString(evt.Data, "error"));
                _ = RefreshVersionsAsync();
                break;
            default:
                State.AddLog("event " + evt.Event);
                break;
        }
    }

    private static bool IsTrue(JsonElement? data, string key) =>
        data is JsonElement { ValueKind: JsonValueKind.Object } d && d.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    private void ShowEStop(bool active, string reason)
    {
        _toldAt = _clock.Elapsed;
        _estopReason = active ? reason : "";
        State.EStopActive = active;
        State.EStop = active ? "作動中（" + Words.EStopReason(State.EStopRequested ? "request" : reason) + "）" : "なし";
    }

    private void ApplyStatus(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return;
        _lastStatus = data;
        _toldAt = _clock.Elapsed;
        if (CarConnection.GetString(data, "mode") is string mode) SetMode(mode);
        if (CarConnection.GetString(data, "startup_mode") is string startup) State.StartupMode = Words.Mode(startup);
        var packVersion = CarConnection.GetString(data, "pack_version");
        if (CarConnection.GetString(data, "logic_name") is string logic)
            State.Versions = $"{logic} {CarConnection.GetString(data, "logic_version")}";
        if (CarConnection.GetString(data, "pack_id") is string packId)
        {
            var description = CarConnection.GetString(data, "pack_description") ?? "";
            State.PackInfo = $"{packId} {packVersion}" + (description.Length > 0 ? " — " + description : "");
            var capabilities = Strings(data, "pack_capabilities");
            State.PackCapabilities = capabilities.Count > 0 ? Capability.Describe(capabilities) : "（記載なし）";
            var scenarios = Strings(data, "pack_scenarios");
            var parent = CarConnection.GetString(data, "pack_parent") ?? "";
            State.PackScenarios = (scenarios.Count > 0 ? string.Join(", ", scenarios) : "（記載なし）") + (parent.Length > 0 ? "　元の版: " + parent : "");
        }
        if (data.TryGetProperty("throttled", out var th) && th.TryGetUInt32(out var throttled)) ApplyThrottled(throttled);
        if (data.TryGetProperty("aux_names", out _))
        {
            _overlay.SetNames(Strings(data, "aux_names"));
            if (_overlay.Names.Count == 0) State.Detections = "（このロジックは検出結果を出力しません）";
        }
        if (data.TryGetProperty("estop", out var es) && es.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ShowEStop(es.ValueKind == JsonValueKind.True, CarConnection.GetString(data, "estop_reason") ?? "");
        if (CarConnection.GetString(data, "state_name") is string state) State.LogicState = Words.State(state);
        if (DriveSettings.TryRead(data, out var settings))
        {
            // A change of ours still waiting to be sent wins over what the car reports meanwhile.
            if (_settingsDue is null) ShowDriveSettings(settings);
            State.DriveSettingsEnabled = _car is not null;
            var max = data.TryGetProperty("max_drive_pwm", out var mx) && mx.TryGetInt32(out var m) ? m : RumiCarApi.PwmMax;
            State.DriveSettingsNote = "車に保存（本体の再起動後も保持）" + (max < RumiCarApi.PwmMax ? $"。最大出力は車の上限 {max}（core.json の max_drive_pwm）まで" : "");
        }
    }

    private static List<string> Strings(JsonElement data, string key)
    {
        var list = new List<string>();
        if (!data.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
        return list;
    }

    private void ApplyThrottled(uint throttled)
    {
        var text = PowerFlags.Describe(throttled);
        State.Power = text;
        _monitor.OnThrottled(throttled);
        var now = (throttled & PowerFlags.UnderVoltageNow) != 0;
        var was = (_lastThrottled & PowerFlags.UnderVoltageNow) != 0;
        if (now && !was) State.AddLog("電源: 車のファームウェアが低電圧を検出しました（" + text + "）");
        else if (!now && was) State.AddLog("電源: 低電圧が解消しました（" + text + "）");
        _lastThrottled = throttled;
    }

    // Telemetry thread.
    private void OnFrameReceived(CarConnection car, TelemetryFrame frame)
    {
        if (!ReferenceEquals(car, Volatile.Read(ref _car))) return;
        _monitor.OnFrame(frame.Header, DateTime.Now);
        Interlocked.Increment(ref _framesReceived);
        if (frame.Jpeg.Length > 0) Interlocked.Increment(ref _imagesReceived);
        Record(frame);
        lock (_frameLock)
        {
            _latestFrame = frame;
            if (frame.Jpeg.Length > 0) _latestImage = frame;
            if (_renderQueued) return;
            _renderQueued = true;
        }
        _post(ShowLatestFrame);
    }

    private void ShowLatestFrame()
    {
        TelemetryFrame? frame, image;
        lock (_frameLock)
        {
            frame = _latestFrame;
            image = _latestImage;
            _latestFrame = _latestImage = null;
            _renderQueued = false;
        }
        if (frame is null || _car is null) return;
        State.Frames = Volatile.Read(ref _framesReceived);
        State.Images = Volatile.Read(ref _imagesReceived);
        var h = frame.Header;
        if (h.Abi != RumiCarApi.Abi && !_abiWarned)
        {
            _abiWarned = true;
            State.AddLog($"警告：車の送るデータの形式（ABI {h.Abi}）がこのアプリ（ABI {RumiCarApi.Abi}）と異なります。車の本体とアプリを同じ Release にしてください"
                         + (h.Abi is RumiCarApi.AbiWithTofCutOff or RumiCarApi.AbiWithoutSteerStrength ? $"（ToF の値は車が {RumiCarApi.TofMaxMmAbi4} mm で打ち切っています）" : "（表示の値は正しくありません）"));
        }
        State.Tof = string.Join(" / ", h.TofMm.Select(RumiCarApi.TofText));
        State.LogicState = h.StateName.Length > 0 ? Words.State(h.StateName) : h.State.ToString();
        State.Command = RumiCarApi.CommandText(h.Steer, h.SteerPwm, h.DriveDir, h.DrivePwm);
        State.LogicCommand = RumiCarApi.CommandText(h.LogicSteer, h.LogicSteerPwm, (h.Flags & 0x2) != 0 ? RumiCarApi.Brake : h.LogicDriveDir, h.LogicDrivePwm);   // FAULT flag: braked
        // The control channel tells every change; a frame from before the change may arrive after it, and must not
        // take the mode back (that would let go of the pad).  Frames count only once nothing has changed for a while.
        if (_clock.Elapsed - _toldAt > FramesLagBehind)
        {
            if (h.Mode.Length > 0 && h.Mode != State.Mode) SetMode(h.Mode);
            if (h.EStop != State.EStopActive) ShowEStop(h.EStop, _estopReason);
        }
        if (h.Throttled != _lastThrottled) ApplyThrottled(h.Throttled);
        var aux = AuxFormat1.Decode(h);
        if (aux is not null || _overlay.Names.Count > 0) State.Detections = _overlay.Describe(aux);
        if (image is null || !State.ShowImage) return;
        // The boxes are those of the image shown, not of a later frame without one.
        var of = image.Header;
        _shownAt = _clock.Elapsed;
        FrameReady?.Invoke(image, State.ShowOverlay ? _overlay.Boxes(AuxFormat1.Decode(of), of.ImageWidth, of.ImageHeight) : Array.Empty<OverlayBox>());
    }

    // --- recording (docs 6.3) -----------------------------------------------------------------------

    // 「収録開始」 was pressed: after an interruption another recording begins with the connection, until 「収録停止」 or 「切断」.
    private bool _keepRecording;
    private TimeSpan _suspendedAt;

    /// <summary>After this long in the background a recording does not go on by itself: the user has done something else.</summary>
    private static readonly TimeSpan KeepRecordingFor = TimeSpan.FromMinutes(10);

    /// <summary>「収録開始」 / 「収録停止」.</summary>
    public void ToggleRecording()
    {
        if (State.Recording) StopRecording();
        else if (_car is not null) StartRecording();
        _keepRecording = State.Recording;
    }

    private SessionInfo SessionDescription() => SessionInfo.FromStatus(_lastStatus, State.Scenario, State.Note,
        CarConnection.GetString(_car?.HelloResult, "car") ?? "", CarConnection.GetString(_car?.HelloResult, "core_version") ?? "",
        ClientName + " " + _appVersion);

    private void StartRecording()
    {
        if (_writer is not null) return;
        try
        {
            // The folder's name carries the car's: only characters that Windows takes as well, where the recording is going.
            var name = new string((CarConnection.GetString(_car?.HelloResult, "car") ?? "").Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '-' : c).ToArray()).Trim(' ', '.');
            if (name.Length == 0) name = CarDefaults.Ssid;
            // The folder is named by the second: after a quick reconnection that name may be taken by the recording before, which must stay.
            var started = DateTimeOffset.Now;
            while (Directory.Exists(Path.Combine(Recordings.SessionsFolder(DataRoot), $"{name}_{started.ToUniversalTime():yyyyMMdd-HHmmss}"))) started = started.AddSeconds(1);
            var writer = new SessionWriter(DataRoot, name, started, SessionDescription());
            lock (_writerLock) _writer = writer;
            State.Recording = true;
            State.RecordingStatus = "収録中: " + Path.GetFileName(writer.Directory);
            RecordingsChanged?.Invoke();
            State.AddLog("収録開始: " + Path.GetFileName(writer.Directory) + (State.Scenario.Trim().Length > 0 ? "（シナリオ: " + State.Scenario.Trim() + "）" : "（シナリオ未設定）"));
        }
        catch (Exception ex)
        {
            State.RecordingStatus = "収録不可: " + ex.Message;
            State.AddLog("収録の開始に失敗: " + ex.Message);
        }
    }

    // Telemetry thread.
    private void Record(TelemetryFrame frame)
    {
        try
        {
            lock (_writerLock) _writer?.Write(frame);
        }
        catch (Exception ex)
        {
            // A full phone, for example: what was written so far stays.
            _post(() =>
            {
                if (!State.Recording) return;
                State.AddLog("収録エラー、収録を停止します: " + ex.Message);
                _keepRecording = false;
                StopRecording();
            });
        }
    }

    private void StopRecording()
    {
        SessionWriter? writer;
        lock (_writerLock)
        {
            writer = _writer;
            _writer = null;
        }
        if (writer is null) return;
        try
        {
            writer.Dispose();
            if (writer.FramesWritten == 0) Directory.Delete(writer.Directory, recursive: true);   // a connection that ended at once
        }
        catch (Exception ex)
        {
            State.AddLog("収録の終了処理に失敗: " + ex.Message);
        }
        State.Recording = false;
        State.RecordingStatus = $"停止（直前の収録: {writer.FramesWritten} フレーム、画像 {writer.ImagesWritten} 枚）";
        State.AddLog($"収録停止: {writer.FramesWritten} フレーム（画像 {writer.ImagesWritten} 枚）, 欠落 {writer.SequenceGaps} 回");
        RecordingsChanged?.Invoke();
    }

    // --- commands -------------------------------------------------------------------------------

    /// <summary>Sends a request and logs its outcome.  Null when the car did it, otherwise why not.</summary>
    private async Task<string?> SendAsync(Func<CarConnection, ControlRequest> build, string description)
    {
        var car = _car;
        if (car is null) return "車に接続していません";
        try
        {
            var r = await car.RequestAsync(build(car), CancellationToken.None);
            State.AddLog(r.Ok ? $"{description}: OK" : $"{description}: 拒否 ({r.Error})");
            return r.Ok ? null : r.Error ?? "拒否されました";
        }
        catch (Exception ex)
        {
            State.AddLog($"{description}: 失敗 ({ex.Message})");
            return ex.Message;
        }
    }

    public Task SetModeAsync(string mode) => SendAsync(car => ControlCodec.SetMode(car.NextId(), mode), "モード " + Words.Mode(mode));

    /// <summary>
    /// 「非常停止」: the car brakes until 「解除」, and the pad has to be pressed
    /// again after that.  Without a connection it is sent as soon as there is one.
    /// </summary>
    public async Task EStopAsync()
    {
        State.EStopRequested = true;
        _manual.Stop();
        ManualTick();
        if (_car is null) State.AddLog("非常停止: 車に接続していないため、接続したときに送ります");
        else await SendEStopAsync();
    }

    private async Task SendEStopAsync()
    {
        if (await SendAsync(car => ControlCodec.EStop(car.NextId()), "非常停止") is null && State.EStopActive) ShowEStop(true, _estopReason);
    }

    /// <summary>「解除」.</summary>
    public async Task EStopClearAsync()
    {
        State.EStopRequested = false;
        _manual.Stop();
        _manualSent = null;   // the car dropped the manual command with the e-stop
        if (_car is null) State.AddLog("非常停止解除: 車に接続していないため、次の接続で非常停止を送るのをやめます（車が非常停止中の場合は、接続してから解除してください）");
        else await SendAsync(car => ControlCodec.EStopClear(car.NextId()), "非常停止解除");
    }

    /// <summary>
    /// An e-stop that the communication caused (heartbeat, disconnected) is cleared
    /// as soon as the car is reachable again; the car moves only on a new touch of
    /// the pad.  An e-stop that was asked for is never cleared here (docs 6.2).
    /// </summary>
    private async Task ClearCommunicationEStopAsync(string reason)
    {
        if (reason != "heartbeat" && reason != "disconnected") return;
        var car = _car;
        if (car is null || _autoClearing || State.EStopRequested) return;
        _autoClearing = true;
        try
        {
            _manual.Stop();
            var r = await car.RequestAsync(ControlCodec.EStopClear(car.NextId()), CancellationToken.None);
            if (!r.Ok)
            {
                State.AddLog("非常停止の自動解除: 拒否 (" + r.Error + ")");
                return;
            }
            _manual.Stop();
            _manualSent = null;
            State.AddLog($"通信が回復したため、非常停止（{Words.EStopReason(reason)}）を自動で解除しました。手動の操作は停止から再開します（パッドを押し直してください）");
        }
        catch (Exception ex)
        {
            if (car.IsConnected) State.AddLog("非常停止の自動解除: 失敗 (" + ex.Message + ")");
        }
        finally
        {
            _autoClearing = false;
        }
    }

    // --- versions (docs 5.2, 6.2) --------------------------------------------------------------------

    private IReadOnlyList<InstalledVersion> Installed => State.InstalledVersions.Select(v => v.Version).ToList();

    public async Task RefreshVersionsAsync()
    {
        var car = _car;
        if (car is null) return;
        try
        {
            var r = await car.RequestAsync(ControlCodec.ListVersions(car.NextId()), CancellationToken.None);
            if (!ReferenceEquals(car, _car)) return;
            if (!r.Ok || r.Result is not JsonElement result)
            {
                State.AddLog("版の一覧: 拒否 (" + r.Error + ")");
                return;
            }
            static string Nested(JsonElement e, string outer, string inner) => e.TryGetProperty(outer, out var o) ? CarConnection.GetString(o, inner) ?? "" : "";
            _currentLogic = Nested(result, "current", "logic");
            _currentPack = Nested(result, "current", "pack");
            _previousLogic = Nested(result, "previous", "logic");
            _previousPack = Nested(result, "previous", "pack");
            State.InstalledVersions.Clear();
            foreach (var (kind, key) in new[] { ("pack", "packs"), ("logic", "logic") })
            {
                if (!result.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var v in list.EnumerateArray())
                {
                    string Text(string name) => CarConnection.GetString(v, name) ?? "";
                    var name = Text("name");
                    State.InstalledVersions.Add(new VersionItem(
                        new InstalledVersion(kind, name, Text("id"), Text("version"), IsTrue(v, "verified"), kind == "pack" ? Text("logic") : ""),
                        name == (kind == "logic" ? _currentLogic : _currentPack), name == (kind == "logic" ? _previousLogic : _previousPack),
                        Text("description"), Strings(v, "capabilities"), Strings(v, "scenarios"), Text("parent"), Text("error")));
                }
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(car, _car)) State.AddLog("版の一覧: 失敗 (" + ex.Message + ")");
        }
    }

    /// <summary>One change of the versions at a time, with the list read again after it.</summary>
    private async Task ChangeVersionsAsync(Func<Task> change)
    {
        if (!State.CanChangeVersions) return;
        State.ChangingVersions = true;
        try
        {
            await change();
            await RefreshVersionsAsync();
        }
        finally
        {
            State.ChangingVersions = false;
        }
    }

    /// <summary>Sends a file picked by the user (<see cref="SendFile"/>); a driving program is activated as well, as on the PC.</summary>
    /// <param name="work">A folder for unpacking, emptied first.</param>
    public Task SendFileAsync(Stream file, string fileName, string work) => ChangeVersionsAsync(async () =>
    {
        var car = _car!;
        try
        {
            State.PushStatus = "確認しています… " + fileName;
            var prepared = await Task.Run(() => SendFile.Prepare(file, fileName, work, DateTime.Now));
            var plan = prepared.Plan;
            State.AddLog($"送信開始: {fileName} → {plan.Kind} {plan.DirectoryName}（{plan.Files.Count} ファイル、{plan.TotalBytes} バイト）");
            var progress = new Progress<long>(sent => { if (State.ChangingVersions) State.PushStatus = $"送信中 {plan.DirectoryName}（{sent * 100 / Math.Max(1, plan.TotalBytes)}%）"; });
            await VersionPush.PushAsync(prepared.Directory, plan, car.RequestAsync, car.NextId, progress, CancellationToken.None);
            State.AddLog("送信完了: " + plan.DirectoryName);
            await RefreshVersionsAsync();
            // The car loads a program before it takes it: one with a mistake is on the car then, but not in use.
            var refusal = prepared.IsProgram ? await ActivateNowAsync("pack", plan.DirectoryName) : null;
            State.PushStatus = !prepared.IsProgram ? $"送信完了: {plan.DirectoryName}（「使う」で切り替え）"
                : refusal is not null && !car.IsConnected ? $"{plan.DirectoryName} を送信しましたが、切り替えの結果を受け取る前に通信が切れました。再接続後に使用中の版を確認してください"
                : refusal is null ? $"送信完了: {plan.DirectoryName} を使用中です（「自動」で走行を開始します）"
                : $"{plan.DirectoryName} を送信しましたが、使用できません。車は元の版（{_currentPack}）のままです: {refusal}";
        }
        catch (Exception ex)
        {
            State.PushStatus = "送信できません: " + ex.Message;
            State.AddLog("送信失敗: " + ex.Message);
        }
    });

    public Task ActivateAsync(VersionItem item) => ChangeVersionsAsync(async () =>
    {
        var refusal = await ActivateNowAsync(item.Version.Kind, item.Version.DirectoryName);
        State.PushStatus = refusal is null ? item.Version.DirectoryName + " に切り替えました" : "切り替えできません: " + refusal;
    });

    /// <summary>Activates one version, bringing the other half along when it belongs to another logic.  Null when done, otherwise why not.</summary>
    private async Task<string?> ActivateNowAsync(string kind, string name)
    {
        var installed = Installed;
        var selected = installed.FirstOrDefault(v => v.Kind == kind && v.DirectoryName == name);
        if (selected is null) return name + " が車の一覧にありません";
        var step = ActivationPlanner.Plan(selected, installed, _currentLogic, _currentPack);
        if (step.Error is not null) { State.AddLog("切り替え: " + step.Error); return step.Error; }
        if (step.Note is not null) State.AddLog("切り替え: " + step.Note);
        return step.IsPair
            ? await SendAsync(car => ControlCodec.ActivatePair(car.NextId(), step.Logic!, step.Pack!), $"切り替え {step.Logic} + {step.Pack}")
            : await SendAsync(car => ControlCodec.Activate(car.NextId(), step.Kind!, step.Name!), "切り替え " + step.Name);
    }

    /// <param name="kind">"logic" or "pack"; both when the previous one belongs to another logic than what stays.</param>
    public Task RollbackAsync(string kind) => ChangeVersionsAsync(async () =>
    {
        var what = kind == "logic" ? "ロジックを戻す" : "データを戻す";
        if (ActivationPlanner.RollbackNeedsBoth(kind, Installed, _currentLogic, _currentPack, _previousLogic, _previousPack))
        {
            State.AddLog($"{what}: 直前の版は別のロジック用なので、ロジックとデータの両方を直前の版（{_previousLogic} + {_previousPack}）に戻します");
            await SendAsync(car => ControlCodec.RollbackBoth(car.NextId()), "ロジックとデータを戻す");
        }
        else
        {
            await SendAsync(car => ControlCodec.Rollback(car.NextId(), kind), what);
        }
    });

    public Task DeleteVersionAsync(VersionItem item) => ChangeVersionsAsync(() =>
        SendAsync(car => ControlCodec.DeleteVersion(car.NextId(), item.Version.Kind, item.Version.DirectoryName), "削除 " + item.Version.DirectoryName));

    // --- manual driving (docs 6.2) ------------------------------------------------------------------

    private void SetMode(string mode)
    {
        State.Mode = mode;
        SetManualMode(mode == DriveMode.Manual);
    }

    /// <summary>Entering or leaving manual mode starts from "stopped, centred" in either case.</summary>
    private void SetManualMode(bool on)
    {
        if (on == _manualMode) return;
        _manualMode = on;
        _manual.Stop();
        _manualSent = null;
        State.ManualEnabled = on;
        if (!on)
        {
            _drivenByHand = null;
            State.ManualStatus = "手動モードで操作可能";
        }
        ManualTick();
    }

    /// <param name="x">−1 (left edge) .. +1 (right edge)</param>
    /// <param name="y">−1 (bottom edge) .. +1 (top edge)</param>
    public void PadDown(double x, double y)
    {
        if (!_manualMode) return;
        _manual.PadDown(x, y);
        ManualTick();
    }

    public void PadMove(double x, double y)
    {
        if (!_manual.Dragging) return;
        _manual.PadMove(x, y);
        ManualTick();
    }

    /// <summary>The finger is off the pad (or the system took the touch away): the car stops.</summary>
    public void PadUp()
    {
        if (!_manual.Dragging) return;
        _manual.PadUp();
        ManualTick();
    }

    private void StopManual(string why)
    {
        if (!_manualMode) return;
        var moving = _manual.Command(_clock.ElapsedMilliseconds).DrivePwm != 0;
        _manual.Stop();
        if (moving) State.AddLog("手動操作: " + why);
        ManualTick();
    }

    /// <summary>To be called every <see cref="TickInterval"/>: sends the manual command when it changed, and the settings when they are due.</summary>
    public void Tick()
    {
        Volatile.Write(ref _lastTick, Stopwatch.GetTimestamp());
        ManualTick();
        if (_shownAt is TimeSpan shown && _clock.Elapsed - shown > ImageIsOld)
        {
            _shownAt = null;
            ImageStale?.Invoke();
        }
        if (_settingsDue is TimeSpan due && _clock.Elapsed >= due)
        {
            _settingsDue = null;
            _ = SendDriveSettingsAsync();
        }
    }

    /// <summary>
    /// On a thread of its own: the heartbeats go on while the UI thread is stuck,
    /// so the car would not stop by itself although a lifted finger goes unnoticed.
    /// </summary>
    private void StopWhenStalled()
    {
        if (_drivenByHand is not { } car || Stopwatch.GetElapsedTime(Volatile.Read(ref _lastTick)) < StallLimit) return;
        _stalled = true;
        _drivenByHand = null;
        _ = SendStopAsync(car);

        static async Task SendStopAsync(CarConnection car)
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
    }

    private void ManualTick()
    {
        if (_stalled)
        {
            _stalled = false;
            _manual.Stop();
            _manualSent = null;
            State.AddLog("手動操作: アプリの処理が一時的に止まったため、車を停止しました（パッドを押し直してください）");
        }
        if (!_manualMode)
        {
            ShowPadMarker(null);
            return;
        }
        var cmd = _manual.Command(_clock.ElapsedMilliseconds);
        State.ManualStatus = (State.EStopActive ? "非常停止中のため車は動きません（「解除」で再開）　" : "")
                             + RumiCarApi.CommandText(cmd.Steer, cmd.SteerPwm, cmd.DriveDir, cmd.DrivePwm);
        var share = Math.Min(1.0, Math.Abs(cmd.SignedDrive) / (double)Math.Max(1, _manual.MaxDrive));
        var y = cmd.SignedDrive == 0 ? 0.0 : Math.Sign(cmd.SignedDrive) * (ManualInput.DriveDeadZone + share * (1.0 - ManualInput.DriveDeadZone));
        ShowPadMarker((cmd.SignedSteer * (1.0 + ManualInput.SteerEnter) / 2.0, y));   // x: the middle of the left / right zone
        var key = (cmd.Steer, cmd.SteerPwm, cmd.DriveDir, cmd.DrivePwm);
        if (_manualSent == key || _car is null) return;
        // One command at a time, so that a slow link is not flooded; but less drive, above all the stop, never waits for an answer.
        if (_manualWaiting > 0 && _manualSent is { } sent && cmd.DrivePwm >= sent.DrivePwm && cmd.DriveDir == sent.DriveDir) return;
        _ = SendManualAsync(_car, key);
    }

    private void ShowPadMarker((double X, double Y)? marker)
    {
        if (marker == _padMarker) return;
        _padMarker = marker;
        PadMarkerChanged?.Invoke(marker);
    }

    private async Task SendManualAsync(CarConnection car, (int Steer, int SteerPwm, int DriveDir, int DrivePwm) c)
    {
        _manualSent = c;   // a refused command is not sent again until it changes
        _drivenByHand = c.DrivePwm > 0 ? car : null;
        _manualWaiting++;
        try
        {
            var r = await car.RequestAsync(ControlCodec.ManualDrive(car.NextId(), c.Steer, c.SteerPwm, c.DriveDir, c.DrivePwm), CancellationToken.None);
            if (!r.Ok) State.AddLog("手動操作: 拒否 (" + r.Error + ")");
        }
        catch (Exception ex)
        {
            // While connected, the command is sent again on the next tick; a lost
            // connection is handled by the reconnection (the command starts from stopped).
            if (!car.IsConnected) return;
            State.AddLog("手動操作の送信失敗: " + ex.Message);
            _manualSent = null;
            return;
        }
        finally
        {
            _manualWaiting--;
        }
        ManualTick();   // the finger may have moved on while the request was out
    }

    // --- drive settings (docs 5.2) --------------------------------------------------------------------

    private void OnStateChanged(string? name)
    {
        switch (name)
        {
            case nameof(DriveState.ManualMaxDrive): _manual.MaxDrive = State.ManualMaxDrive; break;
            case nameof(DriveState.PadSteerStrength): _manual.PadSteerStrength = State.PadSteerStrength; break;
            case nameof(DriveState.ShowImage): if (!State.ShowImage) ImageStale?.Invoke(); return;
        }
        if (_applyingSettings || !State.DriveSettingsEnabled) return;
        switch (name)
        {
            case nameof(DriveState.ManualMaxDrive): _pendingManualMax = true; break;
            case nameof(DriveState.AutoLimit): _pendingAutoLimit = true; break;
            case nameof(DriveState.ManualAccel): _pendingManualAccel = true; break;
            case nameof(DriveState.PadSteerStrength): _pendingPadSteer = true; break;
            default: return;
        }
        _settingsDue = _clock.Elapsed + SettingsDelay;
    }

    /// <summary>Shows the car's settings on the controls without sending them back.</summary>
    private void ShowDriveSettings(DriveSettings s)
    {
        _applyingSettings = true;
        try
        {
            State.ManualMaxDrive = s.ManualMaxPwm;
            State.AutoLimit = s.AutoLimit;
            State.ManualAccel = s.ManualAccelPwmPerS;
            State.PadSteerStrength = s.PadSteerStrength;
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    private async Task SendDriveSettingsAsync()
    {
        var car = _car;
        int? manualMax = _pendingManualMax ? State.ManualMaxDrive : null;
        int? autoLimit = _pendingAutoLimit ? State.AutoLimit : null;
        int? accel = _pendingManualAccel ? State.ManualAccel : null;
        bool? padSteer = _pendingPadSteer ? State.PadSteerStrength : null;
        _pendingManualMax = _pendingAutoLimit = _pendingManualAccel = _pendingPadSteer = false;
        if (car is null || manualMax is null && autoLimit is null && accel is null && padSteer is null) return;
        try
        {
            var r = await car.RequestAsync(ControlCodec.SetDriveSettings(car.NextId(), manualMax, autoLimit, accel, padSteer), CancellationToken.None);
            if (!r.Ok) { State.AddLog("走行の設定: 拒否 (" + r.Error + ")"); return; }
            if (r.Result is not JsonElement res || !DriveSettings.TryRead(res, out var applied)) return;
            var parts = new List<string>();
            if (manualMax is not null) parts.Add($"手動の最大出力 {applied.ManualMaxPwm}");
            if (autoLimit is not null) parts.Add($"自動の最大出力 {applied.AutoLimit}");
            if (accel is not null) parts.Add($"手動の加速 {DriveSettings.AccelText(applied.ManualAccelPwmPerS)}");
            if (padSteer is not null) parts.Add("パッドの操舵の強さ " + (applied.PadSteerStrength ? "横位置に比例" : "常に 255"));
            State.AddLog("走行の設定を車に保存しました: " + string.Join("、", parts));
            if (_settingsDue is null && ReferenceEquals(car, _car)) ShowDriveSettings(applied);   // the caps as the car clamped them (max_drive_pwm)
        }
        catch (Exception ex)
        {
            State.AddLog("走行の設定の送信失敗: " + ex.Message);
        }
    }
}
