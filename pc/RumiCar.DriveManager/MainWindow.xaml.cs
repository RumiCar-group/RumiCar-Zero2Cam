using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RumiCar.Protocol;
using RumiCar.Protocol.Control;
using RumiCar.Protocol.Link;
using RumiCar.Protocol.Packs;
using RumiCar.Protocol.Recording;
using RumiCar.Protocol.Releases;
using RumiCar.Protocol.Telemetry;

namespace RumiCar.DriveManager;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new() { AppVersion = AppVersion };
    private CarConnection? _car;
    private bool _closing;

    // Automatic reconnection after a lost connection (docs 6.2): an attempt every 2 s
    // until connected or until 「再接続を中止」 is pressed.
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(2);
    private CancellationTokenSource? _reconnectCts;
    private string? _lastConnectFailure;   // a failure repeated by the next attempts is logged once
    private bool _autoClearing;            // an automatic estop_clear is on its way

    // The control channel tells every change of the mode and the e-stop; telemetry from before it may arrive this much later.
    private static readonly TimeSpan FramesLagBehind = TimeSpan.FromSeconds(1);
    private TimeSpan _toldAt;              // the last status or e-stop from the control channel

    // Recording runs on the telemetry thread so that every frame is written
    // even when the UI is busy; the lock covers start/stop from the UI thread.
    private readonly object _sessionLock = new();
    private SessionWriter? _session;

    // Display shows the newest frame only; intermediate frames are dropped
    // from the screen (never from the recording) when the UI falls behind.
    private readonly object _frameLock = new();
    private TelemetryFrame? _latestFrame;
    private bool _renderQueued;
    private int _framesReceived;
    private int _imagesReceived;

    // Manual driving: the inputs (pad, scroll, keys) go into the model; a 50 ms
    // timer sends the resulting command whenever it changes (docs 6.2).
    private readonly ManualInput _manual = new();
    private readonly DispatcherTimer _manualTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly ManualSender _manualSender = new();
    private bool _manualMode;

    // Drive settings the car keeps (docs 5.2): a change on a control is sent with
    // set_drive_settings 0.3 s after the last move; values from the car do not echo back.
    private readonly DispatcherTimer _settingsTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _applyingSettings;
    private bool _pendingManualMax, _pendingAutoLimit, _pendingManualAccel, _pendingPadSteer;

    // The PC's Wi-Fi network, every 2 s; the one at connection time is the car's.
    private readonly DispatcherTimer _wifiTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private PcWifi.Status? _wifi;
    private string? _carNetwork;
    private bool _wifiQuerying;
    private bool _wifiHiddenLogged;

    // Why a connection was lost, and putting the PC's Wi-Fi back on the car's network (docs 5.1, 6.2).
    private readonly LinkMonitor _monitor = new();
    private DateTime _lostAt;
    private WifiManager? _wlan;
    private WifiManager.Target? _wifiTarget;      // the car's network: the profile and interface to join it with
    private readonly WifiRecoveryPolicy _wifiPolicy = new();
    private PcNetwork _pcNetwork = PcNetwork.Unknown;
    private bool _wifiActing;                     // a rejoin is in progress
    private string? _lastWifiFailure;             // a connection failure repeated is logged once

    // What list_versions last said is current and previous (directory names), for the activation planner.
    private string _currentLogic = "", _currentPack = "", _previousLogic = "", _previousPack = "";
    private List<InstalledVersion> _installed = new();
    private bool _pushing;
    private bool _makingVideo;
    private string? _lastSessionDirectory;
    private uint _lastThrottled;
    private bool _abiWarned;   // the car's telemetry is not ABI 5: said once per connection
    private JsonElement? _lastStatus;
    private List<string> _auxNames = new();
    // Detectors (by aux slot) that have reported cells: they say where (Local); the others judge the whole view (Global).
    private readonly HashSet<int> _localDetectors = new();

    /// <summary>The release number (X.Y.Z from the tag), or X.Y.Z+g&lt;commit&gt; for a build that is not a release (docs 7.3).</summary>
    private static readonly string AppVersion =
        typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "?";

    // GitHub Releases (docs 6.5): the SD-card dialog and the update check share one client.
    // No overall timeout (an image is 600 MB); each operation cancels itself.
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ReleaseDownloader _releases = new(Http, ProductVersion.Release(AppVersion));
    private IReadOnlyList<ReleaseInfo>? _releaseList;   // the last successful fetch, for the dialog
    private ReleaseInfo? _latestRelease;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Title = "RumiCar 走行管理 " + AppVersion;
        PreviewKeyDown += OnKey;
        PreviewKeyUp += OnKey;
        Deactivated += (_, _) => StopManual("ウィンドウが非アクティブになったため停止");
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ManualMaxDrive)) _manual.MaxDrive = _vm.ManualMaxDrive;
            else if (e.PropertyName == nameof(MainViewModel.InvertHorizontal)) _manual.InvertHorizontal = _vm.InvertHorizontal;
            else if (e.PropertyName == nameof(MainViewModel.PadSteerStrength)) _manual.PadSteerStrength = _vm.PadSteerStrength;
        };
        _manual.MaxDrive = _vm.ManualMaxDrive;
        _manual.PadSteerStrength = _vm.PadSteerStrength;
        _manualSender.Log += _vm.AddLog;
        _manualTimer.Tick += (_, _) => ManualTick();
        _manualTimer.Start();
        _settingsTimer.Tick += async (_, _) =>
        {
            _settingsTimer.Stop();
            await SendDriveSettingsAsync();
        };
        _vm.PropertyChanged += (_, e) =>
        {
            if (_applyingSettings || !_vm.DriveSettingsEnabled) return;
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.ManualMaxDrive): _pendingManualMax = true; break;
                case nameof(MainViewModel.AutoLimit): _pendingAutoLimit = true; break;
                case nameof(MainViewModel.ManualAccel): _pendingManualAccel = true; break;
                case nameof(MainViewModel.PadSteerStrength): _pendingPadSteer = true; break;
                default: return;
            }
            _settingsTimer.Stop();
            _settingsTimer.Start();
        };
        _wifiTimer.Tick += async (_, _) =>
        {
            await RefreshWifiAsync();
            await EvaluateWifiAsync();
        };
        _wifiTimer.Start();
        _ = RefreshWifiAsync();
        OpenWifiManager();
        LoadScenarioHistory();
        _ = CheckLatestReleaseAsync();
    }

    // --- SD card and updates (docs 6.5) ---------------------------------------------------------

    /// <summary>
    /// Looks up the newest Release once at start-up, quietly: the PC is often on
    /// the car's access point without internet, so a failure only leaves the
    /// status at "unknown" and the dialog offers to fetch again.
    /// </summary>
    private async Task CheckLatestReleaseAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            _releaseList = await _releases.FetchReleasesAsync(cts.Token);
            _latestRelease = ReleaseCatalog.Latest(_releaseList);
            UpdateSdCardStatus();
            if (_latestRelease is not null && ReleaseCatalog.CompareVersions(AppVersion, _latestRelease.Version) < 0)
                _vm.AddLog($"新しい Release {_latestRelease.Tag} があります（このアプリは {AppVersion}）。「SD カードを作る…」から車の SD カードを作り直し、アプリは {ReleaseCatalog.ReleasesPageUrl} のインストーラー（RumiCarDriveManager-*-win-x64-setup.exe）を実行して更新してください（このアプリを終了してから。今の版の上に入れると置き換わります）");
        }
        catch (Exception)
        {
            _vm.SdCardStatus = "最新の Release を確認できませんでした（インターネット未接続。「SD カードを作る…」で再取得できます）";
        }
    }

    /// <summary>One line: newest Release vs. this application and the connected car.</summary>
    private void UpdateSdCardStatus()
    {
        var latest = _latestRelease;
        if (latest is null) return;
        var car = CarConnection.GetString(_car?.HelloResult, "core_version");
        var text = $"最新の Release {latest.Tag}（{latest.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "日付不明"}）　／　このアプリ {AppVersion}";
        if (car is not null)
        {
            var cmp = ReleaseCatalog.CompareVersions(car, latest.Version);
            text += cmp < 0 ? $"　／　車の本体 {car}：新しい版があります。SD カードを作り直すと更新できます"
                  : cmp == 0 ? $"　／　車の本体 {car}：最新です"
                  : $"　／　車の本体 {car}";
        }
        _vm.SdCardStatus = text;
    }

    private void OnSdCardClick(object sender, RoutedEventArgs e)
    {
        var car = CarConnection.GetString(_car?.HelloResult, "core_version");
        var dialog = new SdCardWindow(this, _releases, AppVersion, car, _vm.DataRoot, _releaseList, _vm.AddLog);
        dialog.ShowDialog();
        UpdateSdCardStatus();
    }

    // Horizontal scrolling (two fingers sideways on a touchpad, a tilting wheel)
    // arrives only as WM_MOUSEHWHEEL; WPF has no event for it.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
    }

    private const int WM_MOUSEHWHEEL = 0x020E;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL && _manualMode && OverDriveSurface())
        {
            var delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);   // positive = to the right
            _manual.HorizontalWheel(delta, _clock.ElapsedMilliseconds);
            ManualTick();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>Offers the scenario names used before (from &lt;data root&gt;/scenarios.json).</summary>
    private void LoadScenarioHistory()
    {
        _vm.ScenarioHistory.Clear();
        foreach (var e in ScenarioHistory.Load(_vm.DataRoot.Trim())) _vm.ScenarioHistory.Add(e.Name);
    }

    // --- connection ----------------------------------------------------------

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (_reconnectCts is not null)
        {
            _reconnectCts.Cancel();
            _vm.AddLog("自動再接続を中止しました");
            return;
        }
        if (_car is not null)
        {
            await DisconnectAsync();
            return;
        }
        ConnectButton.IsEnabled = false;
        try
        {
            await TryConnectAsync(reconnecting: false, CancellationToken.None);
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Connects to the car at the address shown.  False when the car could not be
    /// reached (logged; while reconnecting, a failure repeated from the previous
    /// attempt is not logged again).
    /// </summary>
    private async Task<bool> TryConnectAsync(bool reconnecting, CancellationToken ct)
    {
        var car = new CarConnection(_vm.Host.Trim());
        car.Log += line => Ui(() => _vm.AddLog(line));
        car.EventReceived += evt => Ui(() => OnCarEvent(evt));
        car.FrameReceived += OnFrameReceived;
        car.Disconnected += ex => Ui(() => OnDisconnected(car, ex));
        if (!reconnecting) _vm.ConnectionState = "接続中…";
        _vm.InUse = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(reconnecting ? 5 : 10));
            await car.ConnectAsync("RumiCarDriveManager", timeout.Token);
            ct.ThrowIfCancellationRequested();
            if (!car.IsConnected) throw new IOException("接続直後に切断されました");   // its Disconnected has come already, before it became _car
        }
        catch (Exception ex)
        {
            await car.DisposeAsync();
            if (ct.IsCancellationRequested) return false;
            var message = ex is OperationCanceledException ? "時間内に応答がありません" : ex.Message;
            if (!reconnecting || message != _lastConnectFailure)
            {
                _vm.AddLog((reconnecting ? "再接続できません: " : "接続失敗: ") + message);
                if (ex.Message.Contains("unsupported protocol version", StringComparison.Ordinal))
                    _vm.AddLog($"車の本体とこのアプリ（{AppVersion}、制御の通信 protocol {ControlProtocol.Version}）の版が対応していません。同じ Release の SD カードイメージ（または .deb）とアプリを使用してください");
                if (reconnecting && ex.Message.Contains("busy", StringComparison.Ordinal))
                    _vm.AddLog($"車は前の接続をまだ閉じていません（受信が途絶えた接続は車が {car.LinkTimeout.TotalSeconds:F0} 秒ほどで閉じます）。再接続を続けます");
            }
            _lastConnectFailure = message;
            if (!reconnecting)
            {
                _vm.ConnectionState = "切断";
                _vm.InUse = false;
            }
            return false;
        }

        _lastConnectFailure = null;
        _car = car;
        _reconnectCts = null;   // when the connection is lost again from here on, a new reconnection begins
        if (!reconnecting) _monitor.Connected(car.HelloResult);
        _wifiPolicy.ObserveLink(_clock.Elapsed, up: true);
        _framesReceived = 0;
        _imagesReceived = 0;
        _vm.Frames = "0";
        _vm.Images = "0";
        _vm.Connected = true;
        _vm.ConnectionState = "接続";
        ConnectButton.Content = "切断";
        _lastStatus = null;
        _lastThrottled = 0;
        _abiWarned = false;
        if (_vm.AutoRecord) StartRecording();   // default: every connection is recorded
        try
        {
            // Before anything else: an emergency stop pressed while the car could not be reached.
            if (_vm.EStopWanted) await SendEStopAsync();
            await RefreshWifiAsync();
            var wifi = _wifi;
            _carNetwork = wifi is { Kind: PcWifi.Kind.Connected } ? wifi.Ssid : null;
            if (_carNetwork is not null) _vm.AddLog($"PC の Wi-Fi: {_carNetwork}（接続中に変化した場合は警告を記録します）");
            UpdateWifiDisplay();
            await FindWifiTargetAsync(CarConnection.GetString(car.HelloResult, "wifi_ssid"));
            var carName = CarConnection.GetString(car.HelloResult, "car");
            var coreVersion = CarConnection.GetString(car.HelloResult, "core_version");
            if (carName is not null) _vm.AddLog($"車両 {carName}, 本体 {coreVersion ?? "?"}, このアプリ {AppVersion}");
            if (coreVersion is not null && !ProductVersion.SameRelease(coreVersion, AppVersion))
                _vm.AddLog($"警告：車の本体（{coreVersion}）とこのアプリ（{AppVersion}）の版が異なります。同じ Release の SD カードイメージ（または .deb）とアプリを使用してください");
            if (coreVersion is not null && _latestRelease is not null && ReleaseCatalog.CompareVersions(coreVersion, _latestRelease.Version) < 0)
                _vm.AddLog($"車の本体 {coreVersion} より新しい Release {_latestRelease.Tag} があります（「SD カードを作る…」で更新できます）");
            UpdateSdCardStatus();
            var status = await car.RequestAsync(ControlCodec.GetStatus(car.NextId()), CancellationToken.None);
            if (!ReferenceEquals(car, _car)) return true;   // disconnected or lost meanwhile
            if (status.Ok && status.Result is JsonElement result)
            {
                ApplyStatus(result);
                if (reconnecting)
                {
                    var throttled = result.TryGetProperty("throttled", out var th) && th.TryGetUInt32(out var flags) ? flags : 0u;
                    if (_monitor.Reconnected(car.HelloResult, throttled, DateTime.Now) is Diagnosis final) ShowDiagnosis(final, isFinal: true);
                }
                // The session started before the status was known: complete its description now.
                lock (_sessionLock) _session?.UpdateInfo(BuildSessionInfo());
                if (result.TryGetProperty("estop", out var es) && es.ValueKind == JsonValueKind.True)
                    await ClearCommunicationEStopAsync(CarConnection.GetString(result, "estop_reason") ?? "");
            }
            else if (!status.Ok) _vm.AddLog("状態取得: 拒否 (" + status.Error + ")");
            await RefreshVersionsAsync();
        }
        catch (Exception ex)
        {
            // The connection itself is watched by CarConnection: when it is lost, OnDisconnected follows.
            _vm.AddLog("接続後の状態取得に失敗: " + ex.Message);
        }
        return true;
    }

    private async Task DisconnectAsync()
    {
        StopRecording();
        var car = _car;
        _car = null;
        _vm.Connected = false;
        _vm.InUse = _reconnectCts is not null;
        _vm.ConnectionState = _reconnectCts is null ? "切断" : "再接続待ち…";
        SetManualMode(false);
        _carNetwork = null;
        _settingsTimer.Stop();
        _pendingManualMax = _pendingAutoLimit = _pendingManualAccel = _pendingPadSteer = false;
        _vm.DriveSettingsEnabled = false;
        _vm.DriveSettingsNote = "接続時に車の設定値を取得します";
        UpdateWifiDisplay();
        ConnectButton.Content = _reconnectCts is null ? "接続" : "再接続を中止";
        _vm.InstalledVersions.Clear();
        _vm.PushStatus = "-";
        _lastStatus = null;
        UpdateSdCardStatus();
        if (car is not null) await car.DisposeAsync();
    }

    /// <summary>
    /// After a lost connection: an attempt every <see cref="ReconnectInterval"/>
    /// until connected, or until 「再接続を中止」 is pressed or the window closes.
    /// </summary>
    private async Task ReconnectLoopAsync(CancellationTokenSource cts)
    {
        _vm.AddLog($"自動で再接続します（{ReconnectInterval.TotalSeconds:F0} 秒ごと。やめるときは「再接続を中止」）");
        _lastConnectFailure = null;
        var attempt = 0;
        var connected = false;
        try
        {
            while (!cts.IsCancellationRequested && _car is null)
            {
                _vm.ConnectionState = "再接続待ち…";
                await Task.Delay(ReconnectInterval, cts.Token);
                attempt++;
                _vm.ConnectionState = $"再接続中…（{attempt} 回目）";
                connected = await TryConnectAsync(reconnecting: true, cts.Token);
                if (connected)
                {
                    if (_car is not null) _vm.AddLog($"再接続しました（{attempt} 回目）");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_reconnectCts, cts)) _reconnectCts = null;
            cts.Dispose();
            if (!connected)   // once connected, the end of that connection has set the state (and the next one may be on its way)
            {
                ConnectButton.Content = "接続";
                _vm.ConnectionState = "切断";
                _vm.InUse = false;
                _monitor.Reset();   // the cause after the loss stays unknown: the note at the loss remains
            }
        }
    }

    /// <summary>What the next (or current) recording is about: the chosen scenario and the car's logic/pack from the last status.</summary>
    private SessionInfo BuildSessionInfo()
    {
        var car = _car;
        return SessionInfo.FromStatus(_lastStatus, _vm.Scenario, _vm.Note,
            CarConnection.GetString(car?.HelloResult, "car") ?? "",
            CarConnection.GetString(car?.HelloResult, "core_version") ?? "",
            "RumiCarDriveManager " + AppVersion);
    }

    private void OnDisconnected(CarConnection source, Exception? ex)
    {
        if (!ReferenceEquals(source, _car)) return;   // already disconnected by the user
        _vm.AddLog(ex is null ? "車両側から接続が切断されました" : "接続が切断されました: " + ex.Message);
        // The loss began with the last data received (a silent link is found only after the link timeout).
        _lostAt = DateTime.Now - source.SinceLastReceived;
        _wifiPolicy.ObserveLink(_clock.Elapsed, up: false);
        ShowDiagnosis(_monitor.Lost(_lostAt, source.EndKind, ex?.Message ?? "車両側から接続が切断されました"), isFinal: false);
        _ = LostAsync();
    }

    /// <summary>The connection was lost (not 「切断」): close it and connect again automatically.</summary>
    private async Task LostAsync()
    {
        CancellationTokenSource? reconnect = null;
        if (!_closing && _reconnectCts is null)
        {
            reconnect = new CancellationTokenSource();
            _reconnectCts = reconnect;   // set first: the button offers 「再接続を中止」 from now on
        }
        await DisconnectAsync();
        if (reconnect is not null) await ReconnectLoopAsync(reconnect);
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (_car is null && _session is null && _reconnectCts is null) return;   // nothing to shut down: close proceeds
        e.Cancel = true;                                 // finish the disconnect first, then close again
        if (_closing) return;
        _closing = true;
        _reconnectCts?.Cancel();
        _reconnectCts = null;
        await DisconnectAsync();
        _wlan?.Dispose();
        _wlan = null;
        await Task.Yield();   // without a connection everything above ran at once, and Close() is refused while Closing is being handled
        Close();
    }

    /// <summary>Runs an update on the UI thread; dropped once the window is shutting down.</summary>
    private void Ui(Action action)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(action, DispatcherPriority.Normal);
    }

    // --- incoming data --------------------------------------------------------

    private void OnCarEvent(ControlEvent evt)
    {
        switch (evt.Event)
        {
            case "status":
                if (evt.Data is JsonElement data) ApplyStatus(data);
                break;
            case "estop":
            {
                var active = evt.Data is JsonElement d && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
                var reason = CarConnection.GetString(evt.Data, "reason") ?? "";
                _toldAt = _clock.Elapsed;
                _vm.EStop = FormatEStop(active, reason);
                _vm.AddLog(active ? "非常停止 作動: " + DescribeEStopReason(reason) : "非常停止 解除");
                // The event got through, so the car is reachable again: an e-stop the link caused is cleared.
                if (active) _ = ClearCommunicationEStopAsync(reason);
                break;
            }
            case "activation":
            {
                var ok = evt.Data is JsonElement d && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
                var error = CarConnection.GetString(evt.Data, "error") ?? "";
                _vm.AddLog(ok ? "切り替え完了: " + (CarConnection.GetString(evt.Data, "logic_dir") ?? "") + " / " + (CarConnection.GetString(evt.Data, "pack_dir") ?? "")
                              : "切り替え失敗（現行版を継続）: " + error);
                _ = RefreshVersionsAsync();
                break;
            }
            default:
                _vm.AddLog("event " + evt.Event);
                break;
        }
    }

    private void ApplyStatus(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Object)
        {
            _lastStatus = data;
            _toldAt = _clock.Elapsed;
        }
        var mode = CarConnection.GetString(data, "mode");
        if (mode is not null) SetMode(mode);
        var startup = CarConnection.GetString(data, "startup_mode");
        if (startup is not null) _vm.StartupMode = DescribeMode(startup);
        var lv = CarConnection.GetString(data, "logic_version");
        var pv = CarConnection.GetString(data, "pack_version");
        if (lv is not null || pv is not null) _vm.Versions = $"{lv ?? "?"} / {pv ?? "?"}";
        var packId = CarConnection.GetString(data, "pack_id");
        if (packId is not null)
        {
            var description = CarConnection.GetString(data, "pack_description") ?? "";
            _vm.PackInfo = $"{packId} {pv ?? ""}" + (description.Length > 0 ? " — " + description : "");
            var capabilities = GetStringList(data, "pack_capabilities");
            _vm.PackCapabilities = capabilities.Count > 0 ? Capability.Describe(capabilities) : "（記載なし）";
            var scenarios = GetStringList(data, "pack_scenarios");
            var parent = CarConnection.GetString(data, "pack_parent") ?? "";
            _vm.PackScenarios = (scenarios.Count > 0 ? string.Join(", ", scenarios) : "（記載なし）") + (parent.Length > 0 ? "　元の版: " + parent : "");
        }
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("throttled", out var th) && th.TryGetUInt32(out var throttled))
            ApplyThrottled(throttled);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("aux_names", out _))
        {
            var names = GetStringList(data, "aux_names");
            if (!names.SequenceEqual(_auxNames)) _localDetectors.Clear();   // another logic or pack: learn the kinds afresh
            _auxNames = names;
            if (_auxNames.Count == 0) { _vm.Detections = "（このロジックは検出結果を出力しません）"; Overlay.Children.Clear(); }
        }
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("battery_mv", out var mv) && mv.TryGetInt32(out var millivolts))
            _vm.Battery = FormatBattery(millivolts);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("estop", out var es) && (es.ValueKind == JsonValueKind.True || es.ValueKind == JsonValueKind.False))
            _vm.EStop = FormatEStop(es.ValueKind == JsonValueKind.True, CarConnection.GetString(data, "estop_reason") ?? "");
        var stateName = CarConnection.GetString(data, "state_name");
        if (stateName is not null) _vm.LogicState = FormatState(stateName);
        if (DriveSettings.TryRead(data, out var settings))
        {
            // A change of ours still waiting to be sent wins over what the car reports meanwhile.
            if (!_settingsTimer.IsEnabled) ApplyDriveSettings(settings);
            _vm.DriveSettingsEnabled = _car is not null;
            var max = data.TryGetProperty("max_drive_pwm", out var mx) && mx.TryGetInt32(out var m) ? m : RumiCarApi.PwmMax;
            _vm.DriveSettingsNote = "車に保存（本体の再起動後も保持）" + (max < RumiCarApi.PwmMax ? $"。最大出力は車の上限 {max}（core.json の max_drive_pwm）まで" : "");
        }
        else if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("mode", out _))
        {
            _vm.DriveSettingsEnabled = false;
            _vm.DriveSettingsNote = "車の本体 0.6.0 以降で使用可";
        }
    }

    // --- drive settings and the PC's Wi-Fi ---------------------------------------------------------

    /// <summary>Shows the car's drive settings on the controls without sending them back.</summary>
    private void ApplyDriveSettings(DriveSettings s)
    {
        _applyingSettings = true;
        try
        {
            _vm.ManualMaxDrive = s.ManualMaxPwm;
            _vm.AutoLimit = s.AutoLimit;
            _vm.ManualAccel = s.ManualAccelPwmPerS;
            _vm.PadSteerStrength = s.PadSteerStrength;
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    /// <summary>Sends the settings changed on the controls (set_drive_settings); the car saves them and answers with all four.</summary>
    private async Task SendDriveSettingsAsync()
    {
        var car = _car;
        if (car is null || !_vm.DriveSettingsEnabled) return;
        int? manualMax = _pendingManualMax ? _vm.ManualMaxDrive : null;
        int? autoLimit = _pendingAutoLimit ? _vm.AutoLimit : null;
        int? accel = _pendingManualAccel ? _vm.ManualAccel : null;
        bool? padSteer = _pendingPadSteer ? _vm.PadSteerStrength : null;
        _pendingManualMax = _pendingAutoLimit = _pendingManualAccel = _pendingPadSteer = false;
        if (manualMax is null && autoLimit is null && accel is null && padSteer is null) return;
        try
        {
            var r = await car.RequestAsync(ControlCodec.SetDriveSettings(car.NextId(), manualMax, autoLimit, accel, padSteer), CancellationToken.None);
            if (!r.Ok) { _vm.AddLog("走行の設定: 拒否 (" + r.Error + ")"); return; }
            if (r.Result is JsonElement res && DriveSettings.TryRead(res, out var applied))
            {
                var parts = new List<string>();
                if (manualMax is not null) parts.Add($"手動の最大出力 {applied.ManualMaxPwm}");
                if (autoLimit is not null) parts.Add($"自動の最大出力 {applied.AutoLimit}");
                if (accel is not null) parts.Add($"手動の加速 {DriveSettings.AccelText(applied.ManualAccelPwmPerS)}");
                if (padSteer is not null) parts.Add("パッドの操舵の強さ " + (applied.PadSteerStrength ? "横位置に比例" : "常に 255"));
                _vm.AddLog("走行の設定を車に保存しました: " + string.Join("、", parts));
                if (!_settingsTimer.IsEnabled) ApplyDriveSettings(applied);   // the caps clamped by the car (max_drive_pwm)
            }
        }
        catch (Exception ex)
        {
            _vm.AddLog("走行の設定の送信失敗: " + ex.Message);
        }
    }

    private async Task RefreshWifiAsync()
    {
        if (_wifiQuerying) return;
        _wifiQuerying = true;
        try
        {
            var before = _wifi;
            var now = await Task.Run(() => PcWifi.Query());
            _wifi = now;
            if (now.Kind == PcWifi.Kind.Connected) SetPcNetwork(_wifiTarget is not null ? (now.Ssid == _wifiTarget.Ssid ? PcNetwork.CarNetwork : PcNetwork.OtherNetwork)
                                                                : _carNetwork is not null ? (now.Ssid == _carNetwork ? PcNetwork.CarNetwork : PcNetwork.OtherNetwork) : PcNetwork.Unknown);
            else if (now.Kind == PcWifi.Kind.Disconnected) SetPcNetwork(PcNetwork.NotConnected);
            // With the WLAN notifications the changes are logged as they happen (OnWifiNotice).
            if (_wlan is null && before is not null && _carNetwork is not null && _car is not null
                && (before.Kind != now.Kind || before.Ssid != now.Ssid))
            {
                _vm.AddLog(now.Kind == PcWifi.Kind.Connected
                    ? $"警告：PC の Wi-Fi が {_carNetwork} から {now.Ssid} に切り替わりました（車との通信が切断されます）"
                    : $"警告：PC の Wi-Fi が {_carNetwork} から切断されました（{Describe(now)}）");
            }
            if (now.Kind == PcWifi.Kind.Hidden && !_wifiHiddenLogged)
            {
                _wifiHiddenLogged = true;
                _vm.AddLog("PC の Wi-Fi のネットワーク名を取得できません。Windows の 設定 → プライバシーとセキュリティ → 位置情報 →「デスクトップ アプリに位置情報へのアクセスを許可する」をオンにすると取得できます");
            }
            UpdateWifiDisplay();
        }
        catch (Exception ex)
        {
            _vm.PcWifi = "PC の Wi-Fi: 取得不可";
            _vm.PcWifiHint = ex.Message;
        }
        finally
        {
            _wifiQuerying = false;
        }
    }

    private static string Describe(PcWifi.Status s) => s.Kind switch
    {
        PcWifi.Kind.Connected => s.Ssid,
        PcWifi.Kind.Disconnected => "未接続",
        PcWifi.Kind.NoWifi => "Wi-Fi なし",
        PcWifi.Kind.Hidden => "名前を取得不可",
        _ => "取得不可",
    };

    private void UpdateWifiDisplay()
    {
        var w = _wifi;
        if (w is null) return;
        var off = _carNetwork is not null && _car is not null && (w.Kind != PcWifi.Kind.Connected || w.Ssid != _carNetwork);
        _vm.PcWifiWarning = off;
        _vm.PcWifi = "PC の Wi-Fi: " + Describe(w) + (off ? $"（車の {_carNetwork} から切断）" : "");
        _vm.PcWifiHint = w.Kind == PcWifi.Kind.Hidden
            ? "Windows 11 24H2 以降は、設定 → プライバシーとセキュリティ → 位置情報 →「デスクトップ アプリに位置情報へのアクセスを許可する」をオンにするとネットワーク名を取得できます"
            : "この PC が現在接続している Wi-Fi。車の AP（既定 RumiCar）から切断されると赤色で表示します。"
              + "\nWindows はインターネットに接続できない AP から自動で別のネットワークへ切り替えることがあります（README 10 章）"
              + (w.Detail.Length > 0 ? "\n" + w.Detail : "");
    }

    // --- why the link was lost, and the PC's Wi-Fi (docs 5.1, 6.2) ----------------------------

    /// <summary>The first note at the loss (the cause is judged at the reconnect), or the final one.</summary>
    private void ShowDiagnosis(Diagnosis d, bool isFinal)
    {
        _vm.LinkNote = $"{_lostAt:HH:mm:ss} {d.Headline}" + (isFinal ? "" : "（原因は再接続のときに判定します）");
        _vm.LinkNoteDetail = d.Details.Count == 0 ? d.Headline : string.Join("\n", d.Details);
        _vm.AddLog((isFinal ? "通信断の診断: " : "通信断: ") + d.Headline);
        foreach (var line in d.Details) _vm.AddLog("  " + line);
    }

    private void OpenWifiManager()
    {
        _wlan = WifiManager.TryOpen(out var problem);
        if (_wlan is null)
        {
            _vm.AddLog("PC の Wi-Fi を監視できません（" + problem + "）。PC の Wi-Fi の自動つなぎ直しは行いません");
            return;
        }
        _wlan.NoticeReceived += notice => Ui(() => OnWifiNotice(notice));
    }

    /// <summary>
    /// The profile and interface of the car's network, after a connection: the
    /// network the car tells (hello wifi_ssid, core 0.8.0), otherwise the one the
    /// PC is on.  Not when the PC reaches the car from another network.
    /// </summary>
    private async Task FindWifiTargetAsync(string? carSsid)
    {
        var wlan = _wlan;
        if (wlan is null) return;
        var known = carSsid ?? _carNetwork;
        if (string.IsNullOrEmpty(known))
        {
            if (_wifiTarget is null)
                _vm.AddLog("車の本体が 0.8.0 より前で、PC の Wi-Fi のネットワーク名も取得できないため、PC の Wi-Fi の自動つなぎ直しは行いません");
            return;
        }
        string ssid = known;
        if (_wifi is { Kind: PcWifi.Kind.Connected } w && w.Ssid != ssid)
        {
            _wifiTarget = null;
            _monitor.PcWifiWatched = false;
            _vm.AddLog($"PC は車のネットワーク（{ssid}）以外の {w.Ssid} から車に接続しています。PC の Wi-Fi の自動つなぎ直しは行いません");
            return;
        }
        if (_wifiTarget?.Ssid == ssid) return;
        var (target, problem) = await Task.Run(() => (wlan.FindTarget(ssid, out var p), p));
        _wifiTarget = target;
        // The notifications are followed for the interface of the car's network only: without it, they say nothing about the link.
        _monitor.PcWifiWatched = target is not null;
        _vm.AddLog(target is null
            ? "PC の Wi-Fi の自動つなぎ直し: " + problem
            : $"PC の Wi-Fi の自動つなぎ直しの対象: {ssid}（プロファイル {target.Profile}、{target.InterfaceName}）");
        if (target is not null && _pcNetwork == PcNetwork.Unknown && _wifi is { Kind: PcWifi.Kind.Connected }) SetPcNetwork(PcNetwork.CarNetwork);
    }

    private void SetPcNetwork(PcNetwork network)
    {
        _pcNetwork = network;
        _wifiPolicy.ObserveNetwork(_clock.Elapsed, network);
    }

    /// <summary>A WLAN notification of the interface that joins the car's network (UI thread).</summary>
    private void OnWifiNotice(WifiManager.Notice n)
    {
        var target = _wifiTarget;
        if (target is null || n.Interface != target.Interface) return;
        var name = n.Ssid.Length > 0 ? n.Ssid : n.Profile;
        var isCar = n.Profile == target.Profile || n.Ssid == target.Ssid;
        var inUse = _car is not null || _reconnectCts is not null;
        var wasCar = _pcNetwork == PcNetwork.CarNetwork;
        PcWifiEvent? e = null;
        switch (n.Kind)
        {
            case WifiManager.NoticeKind.ConnectionComplete when isCar:
                SetPcNetwork(PcNetwork.CarNetwork);
                _lastWifiFailure = null;
                if (!wasCar) e = new PcWifiEvent(DateTime.Now, PcWifiChange.BackOnCarNetwork, name, "");
                break;
            case WifiManager.NoticeKind.ConnectionComplete:
                SetPcNetwork(PcNetwork.OtherNetwork);
                e = new PcWifiEvent(DateTime.Now, PcWifiChange.MovedToOtherNetwork, name, "");
                break;
            case WifiManager.NoticeKind.Disconnected:
                SetPcNetwork(PcNetwork.NotConnected);
                if (isCar) e = new PcWifiEvent(DateTime.Now, PcWifiChange.LeftCarNetwork, name, n.Reason);
                break;
            case WifiManager.NoticeKind.ConnectionFailed when isCar:
                e = new PcWifiEvent(DateTime.Now, PcWifiChange.ConnectFailed, name, n.Reason);
                break;
        }
        if (e is null) return;
        _monitor.OnPcWifi(e);
        if (inUse)
        {
            switch (e.Change)
            {
                case PcWifiChange.LeftCarNetwork:
                    _vm.AddLog($"PC の Wi-Fi が車のネットワーク（{name}）から切断されました" + (e.Reason.Length > 0 ? "：" + e.Reason : ""));
                    break;
                case PcWifiChange.MovedToOtherNetwork:
                    _vm.AddLog($"警告：PC の Wi-Fi が別のネットワーク（{name}）に切り替わりました");
                    break;
                case PcWifiChange.BackOnCarNetwork:
                    _vm.AddLog($"PC の Wi-Fi が車のネットワーク（{name}）に接続しました");
                    break;
                case PcWifiChange.ConnectFailed:
                    var failure = e.Reason.Length > 0 ? e.Reason : "理由不明";
                    if (failure != _lastWifiFailure) _vm.AddLog($"車のネットワーク（{name}）に接続できません：{failure}");
                    _lastWifiFailure = failure;
                    break;
            }
        }
        // On another network the car cannot be reached: the connection is over now, not after the link timeout.
        if (e.Change == PcWifiChange.MovedToOtherNetwork && _car is { } car)
            car.Abort(new IOException($"PC の Wi-Fi が別のネットワーク（{name}）に切り替わりました"));
        _ = EvaluateWifiAsync();
    }

    /// <summary>Puts the PC's Wi-Fi back on the car's network when the policy says so (UI thread).</summary>
    private async Task EvaluateWifiAsync()
    {
        var wlan = _wlan;
        var target = _wifiTarget;
        if (wlan is null || target is null || _wifiActing || _closing) return;
        var wanted = _car is not null || _reconnectCts is not null;
        switch (_wifiPolicy.Decide(_clock.Elapsed, _vm.AutoWifi, wanted))
        {
            case WifiAction.Connect:
            {
                _vm.AddLog($"PC の Wi-Fi を車のネットワーク（{target.Ssid}）に接続します");
                var error = await Task.Run(() => wlan.Connect(target));
                if (error.Length > 0) _vm.AddLog("PC の Wi-Fi の接続を要求できません: " + error);
                break;
            }
            case WifiAction.Rejoin:
            {
                _wifiActing = true;
                try
                {
                    _vm.AddLog($"車に届かない状態が {WifiRecoveryPolicy.RejoinAfter.TotalSeconds:F0} 秒以上続いているため、PC の Wi-Fi を車のネットワーク（{target.Ssid}）につなぎ直します");
                    var error = await wlan.RejoinAsync(target);
                    if (error.Length > 0) _vm.AddLog("PC の Wi-Fi をつなぎ直せません: " + error);
                }
                finally
                {
                    _wifiActing = false;
                }
                break;
            }
        }
    }

    private static List<string> GetStringList(JsonElement data, string key)
    {
        var list = new List<string>();
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
        return list;
    }

    private static string DescribeMode(string mode) => mode switch
    {
        DriveMode.Auto => "自動",
        DriveMode.Manual => "手動",
        DriveMode.RecordOnly => "収録のみ",
        _ => mode,
    };

    /// <summary>Shows the firmware's power flags and logs under-voltage edges (docs 3.9).</summary>
    private void ApplyThrottled(uint throttled)
    {
        var text = PowerFlags.Describe(throttled);
        if (_vm.Power != text) _vm.Power = text;
        _monitor.OnThrottled(throttled);
        var nowUv = (throttled & PowerFlags.UnderVoltageNow) != 0;
        var wasUv = (_lastThrottled & PowerFlags.UnderVoltageNow) != 0;
        if (nowUv && !wasUv) _vm.AddLog("電源: 車のファームウェアが低電圧を検出しました（" + text + "）");
        else if (!nowUv && wasUv) _vm.AddLog("電源: 低電圧が解消しました（" + text + "）");
        else if ((throttled & PowerFlags.UnderVoltageSinceBoot) != 0 && (_lastThrottled & PowerFlags.UnderVoltageSinceBoot) == 0 && _lastThrottled != 0)
            _vm.AddLog("電源: 起動後に低電圧が発生していました（" + text + "）");
        _lastThrottled = throttled;
    }

    private string FormatEStop(bool active, string reason) =>
        active ? "作動中（" + DescribeEStopReason(_vm.EStopWanted ? "request" : reason) + "）" : _vm.EStopWanted ? "送信待ち" : "なし";

    private static string DescribeEStopReason(string reason) => reason switch
    {
        "request" => "PC からの要求",
        "heartbeat" => "heartbeat 途絶",
        "disconnected" => "手動モード中に切断",
        "" => "-",
        _ => reason,
    };

    /// <summary>
    /// Steering plus drive as the RumiCar library calls that would produce them:
    /// RC_steer(LEFT, 128) / RC_drive(FORWARD, 150), RC_steer(LEFT) for full
    /// steering.  The same words and numbers as in an Arduino sketch,
    /// RasPi/RumiCar.py or drive.py.
    /// </summary>
    private static string DescribeCommand(int steer, int steerPwm, int driveDir, int drivePwm) => RumiCarApi.CommandText(steer, steerPwm, driveDir, drivePwm);

    private void SetMode(string mode)
    {
        _vm.Mode = mode;
        SetManualMode(mode == DriveMode.Manual);
    }

    /// <summary>Entering or leaving manual mode starts from "stopped, centred" in either case.</summary>
    private void SetManualMode(bool on)
    {
        if (on == _manualMode) return;
        _manualMode = on;
        _manual.Stop();
        DrivePad.ReleaseMouseCapture();
        _manualSender.Restart();
        _vm.ManualEnabled = on;
        ManualTick();
    }

    // Telemetry thread.
    private void OnFrameReceived(TelemetryFrame frame)
    {
        _monitor.OnFrame(frame.Header, DateTime.Now);
        Interlocked.Increment(ref _framesReceived);
        if (frame.Jpeg.Length > 0) Interlocked.Increment(ref _imagesReceived);
        try
        {
            lock (_sessionLock) _session?.Write(frame);
        }
        catch (Exception ex)
        {
            Ui(() =>
            {
                _vm.AddLog("収録エラー、収録を停止します: " + ex.Message);
                StopRecording();
            });
        }

        bool queue;
        lock (_frameLock)
        {
            _latestFrame = frame;
            queue = !_renderQueued;
            _renderQueued = true;
        }
        if (queue) Ui(RenderLatestFrame);
    }

    // UI thread.
    private void RenderLatestFrame()
    {
        TelemetryFrame? frame;
        lock (_frameLock)
        {
            frame = _latestFrame;
            _latestFrame = null;
            _renderQueued = false;
        }
        if (frame is null) return;

        _vm.Frames = Volatile.Read(ref _framesReceived).ToString();
        _vm.Images = Volatile.Read(ref _imagesReceived).ToString();
        var h = frame.Header;
        if (h.Abi != RumiCarApi.Abi && !_abiWarned)
        {
            _abiWarned = true;
            _vm.AddLog(h.Abi switch
            {
                RumiCarApi.AbiWithTofCutOff =>
                    $"注意：車の送るデータの形式は ABI {h.Abi}（本体 0.5.x・0.6.x）で、ToF の値は車が {RumiCarApi.TofMaxMmAbi4} mm で打ち切っています（それより先は -3 範囲外）。表示・収録はその値のままです（このアプリは ABI {RumiCarApi.Abi}：ToF 0〜{RumiCarApi.TofMaxMm}）",
                RumiCarApi.AbiWithoutSteerStrength =>
                    $"注意：車の送るデータの形式は ABI {h.Abi}（本体 0.4.x）で、ToF の値は車が {RumiCarApi.TofMaxMmAbi4} mm で打ち切っており、操舵の強さ（RC_steer の第 2 引数）を含みません。左右の操舵は強さ 255（最大）として表示・収録します（このアプリは ABI {RumiCarApi.Abi}）",
                _ =>
                    $"警告：車の送るデータの形式（ABI {h.Abi}）がこのアプリ（ABI {RumiCarApi.Abi}：ToF 0〜{RumiCarApi.TofMaxMm} / -1 / -3、RC_steer（強さ 0〜255 を含む）・RC_drive の値）と異なります。表示と収録の値は正しくありません",
            });
        }
        _vm.Tof = $"{FormatTof(h.TofMm[0])} / {FormatTof(h.TofMm[1])} / {FormatTof(h.TofMm[2])}";
        _vm.LogicState = h.StateName.Length > 0 ? FormatState(h.StateName) : h.State.ToString();
        _vm.Command = DescribeCommand(h.Steer, h.SteerPwm, h.DriveDir, h.DrivePwm);
        _vm.LogicCommand = DescribeCommand(h.LogicSteer, h.LogicSteerPwm, (h.Flags & 0x2) != 0 ? RumiCarApi.Brake : h.LogicDriveDir, h.LogicDrivePwm);   // FAULT flag: braked
        // A frame from before a change must not take the mode back (that would let go of the keys and the pad):
        // frames count only once the control channel has told nothing new for a while.
        if (_car is not null && _clock.Elapsed - _toldAt > FramesLagBehind)
        {
            if (h.Mode.Length > 0 && h.Mode != _vm.Mode) SetMode(h.Mode);
            var estopText = h.EStop ? "作動中" : FormatEStop(false, "");
            if (!_vm.EStop.StartsWith(estopText, StringComparison.Ordinal)) _vm.EStop = estopText;
        }
        if (h.LogicVersion.Length > 0 || h.PackVersion.Length > 0) _vm.Versions = $"{h.LogicVersion} / {h.PackVersion}";
        if (h.BatteryMillivolts > 0) _vm.Battery = FormatBattery(h.BatteryMillivolts);
        if (h.Throttled != _lastThrottled || _vm.Power == "-") ApplyThrottled(h.Throttled);
        // A pack switch shows up in telemetry first; the status event that follows brings its description.
        if (h.PackId.Length > 0 && !_vm.PackInfo.StartsWith(h.PackId + " " + h.PackVersion, StringComparison.Ordinal))
            _vm.PackInfo = $"{h.PackId} {h.PackVersion}";

        var aux = AuxFormat1.Decode(h);
        _vm.Detections = DescribeDetections(aux);

        if (frame.Jpeg.Length == 0 || !_vm.ShowImage) return;   // hidden: no decoding either
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(frame.Jpeg);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            _vm.Image = bmp;
            if (h.ImageWidth > 0 && h.ImageHeight > 0 && (ImageSurface.Width != h.ImageWidth || ImageSurface.Height != h.ImageHeight))
            {
                ImageSurface.Width = h.ImageWidth;
                ImageSurface.Height = h.ImageHeight;
            }
            DrawOverlay(aux, h.ImageWidth, h.ImageHeight);
        }
        catch (Exception ex)
        {
            _vm.AddLog("画像の表示に失敗: " + ex.Message);
        }
    }

    private string DescribeDetections(AuxFormat1.Decoded? aux)
    {
        if (aux is null) return _auxNames.Count == 0 ? "-" : "（このフレームには検出結果がありません）";
        NoteDetectorKinds(aux);
        var parts = new List<string>();
        foreach (var d in aux.Detections)
        {
            var name = d.Index < _auxNames.Count ? Capability.DescribeDetector(_auxNames[d.Index]) : $"#{d.Index}";
            var mark = d.Active ? " ●" : d.Present ? " ○" : "";
            parts.Add(_localDetectors.Contains(d.Index) ? $"{name} {d.Score:F2} ({d.CellX},{d.CellY}) ×{d.Cells}{mark}" : $"{name} {d.Score:F2}{mark}");
        }
        return string.Join("　", parts);
    }

    /// <summary>A detector that reports cells says where it looks (Local); a present Local detector always has at
    /// least one cell, so by the time a detector is drawn its kind is known. Global ones never report cells.</summary>
    private void NoteDetectorKinds(AuxFormat1.Decoded aux)
    {
        foreach (var d in aux.Detections)
            if (d.Cells > 0) _localDetectors.Add(d.Index);
    }

    /// <summary>Boxes for the detectors' best cells in image pixels (the Viewbox scales them with the
    /// image); a detector of the whole view (no cells) frames the whole image instead.</summary>
    private void DrawOverlay(AuxFormat1.Decoded? aux, int imageWidth, int imageHeight)
    {
        Overlay.Children.Clear();
        if (aux is null || !_vm.ShowOverlay || imageWidth <= 0 || imageHeight <= 0) return;
        NoteDetectorKinds(aux);
        var cellW = imageWidth / (double)aux.GridX;
        var cellH = imageHeight / (double)aux.GridY;
        var frames = 0;   // whole-view detectors drawn so far (their labels are stacked)
        foreach (var d in aux.Detections)
        {
            if (!d.Present && !d.Active) continue;
            var name = d.Index < _auxNames.Count ? _auxNames[d.Index] : "";
            var brush = name.Contains("red", StringComparison.Ordinal) ? System.Windows.Media.Brushes.Red
                      : name.Contains("green", StringComparison.Ordinal) ? System.Windows.Media.Brushes.Lime
                      : name.Contains("vehicle", StringComparison.Ordinal) ? System.Windows.Media.Brushes.DeepSkyBlue
                      : name.Contains("intersection", StringComparison.Ordinal) ? System.Windows.Media.Brushes.Orange
                      : System.Windows.Media.Brushes.Yellow;
            var whole = !_localDetectors.Contains(d.Index);
            var inset = whole ? 2 + 4 * frames : 0;
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = whole ? imageWidth - 2 * inset : cellW,
                Height = whole ? imageHeight - 2 * inset : cellH,
                Stroke = brush,
                StrokeThickness = d.Active ? 3 : 1,
                Opacity = 0.9,
            };
            var left = whole ? inset : d.CellX * cellW;
            var top = whole ? inset : d.CellY * cellH;
            System.Windows.Controls.Canvas.SetLeft(rect, left);
            System.Windows.Controls.Canvas.SetTop(rect, top);
            Overlay.Children.Add(rect);
            var label = new System.Windows.Controls.TextBlock
            {
                Text = $"{Capability.DescribeDetector(name)} {d.Score:F2}",
                Foreground = brush,
                FontSize = 10,
                FontWeight = System.Windows.FontWeights.SemiBold,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(160, 0, 0, 0)),
                Padding = new Thickness(2, 0, 2, 0),
            };
            System.Windows.Controls.Canvas.SetLeft(label, whole ? inset + 2 : d.CellX * cellW);
            System.Windows.Controls.Canvas.SetTop(label, whole ? inset + 2 + 13 * frames : Math.Max(0, d.CellY * cellH - 13));
            Overlay.Children.Add(label);
            if (whole) frames++;
        }
    }

    /// <summary>RC_read values: the distance, or the code with its meaning (-1 タイムアウト, -3 範囲外).</summary>
    private static string FormatTof(int mm) => RumiCarApi.TofText(mm);

    /// <summary>"SIGNAL_STOP（赤信号で停止）" for the states of the shipped logics, the bare name for others.</summary>
    private static string FormatState(string name)
    {
        var text = Capability.DescribeState(name);
        return text.Length > 0 ? $"{name}（{text}）" : name;
    }

    private static string FormatBattery(int millivolts) => $"{millivolts / 1000.0:F2} V";

    // --- commands ---------------------------------------------------------------

    private async Task SendAsync(Func<CarConnection, ControlRequest> build, string description)
    {
        var car = _car;
        if (car is null) return;
        try
        {
            var r = await car.RequestAsync(build(car), CancellationToken.None);
            _vm.AddLog(r.Ok ? $"{description}: OK" : $"{description}: 拒否 ({r.Error})");
        }
        catch (Exception ex)
        {
            _vm.AddLog($"{description}: 失敗 ({ex.Message})");
        }
    }

    /// <summary>
    /// An e-stop that the communication caused (heartbeat 途絶, 手動モード中に切断) is
    /// cleared as soon as the car is reachable again (docs 6.2).  The car dropped
    /// the manual command with the e-stop, and the PC's manual input starts from
    /// stopped as well, so the car moves again only on a new key press or pad
    /// touch.  An e-stop from 「非常停止」 is never cleared here, also when the
    /// car still gives the link's reason for it (<see cref="MainViewModel.EStopWanted"/>).
    /// </summary>
    private async Task ClearCommunicationEStopAsync(string reason)
    {
        if (reason != "heartbeat" && reason != "disconnected") return;
        var car = _car;
        if (car is null || _autoClearing || _vm.EStopWanted) return;
        _autoClearing = true;
        try
        {
            var r = await car.RequestAsync(ControlCodec.EStopClear(car.NextId()), CancellationToken.None);
            if (!r.Ok)
            {
                _vm.AddLog("非常停止の自動解除: 拒否 (" + r.Error + ")");
                return;
            }
            _manual.Stop();
            DrivePad.ReleaseMouseCapture();
            _manualSender.Restart();
            _vm.AddLog($"通信が回復したため、非常停止（{DescribeEStopReason(reason)}）を自動で解除しました。手動の操作は停止から再開します（キー・パッドを操作し直してください）");
            ManualTick();
        }
        catch (Exception ex)
        {
            if (car.IsConnected) _vm.AddLog("非常停止の自動解除: 失敗 (" + ex.Message + ")");
        }
        finally
        {
            _autoClearing = false;
        }
    }

    /// <summary>
    /// 「非常停止」: the car brakes until 「非常停止解除」, and the keys and the pad
    /// start from stopped after that.  Without a connection it is sent as soon
    /// as there is one.
    /// </summary>
    private async void OnEStopClick(object sender, RoutedEventArgs e)
    {
        _vm.EStopWanted = true;
        if (!_vm.EStop.StartsWith("作動中", StringComparison.Ordinal)) _vm.EStop = FormatEStop(false, "");
        StopManual(null);
        if (_car is null) _vm.AddLog("非常停止: 車に接続していないため、接続したときに送ります");
        else await SendEStopAsync();
    }

    private async Task SendEStopAsync()
    {
        await SendAsync(car => ControlCodec.EStop(car.NextId()), "非常停止");
        // No event comes when the car was already in an e-stop that the link caused: it is the user's now.
        if (_vm.EStopWanted && _vm.EStop.StartsWith("作動中", StringComparison.Ordinal)) _vm.EStop = FormatEStop(true, "");
    }

    private async void OnEStopClearClick(object sender, RoutedEventArgs e)
    {
        _vm.EStopWanted = false;
        if (_vm.EStop == "送信待ち") _vm.EStop = FormatEStop(false, "");
        _manualSender.Restart();   // the car dropped the manual command with the e-stop
        StopManual(null);
        if (_car is null) _vm.AddLog("非常停止解除: 車に接続していないため、次の接続で非常停止を送るのをやめます（車が非常停止中の場合は、接続してから解除してください）");
        else await SendAsync(car => ControlCodec.EStopClear(car.NextId()), "非常停止解除");
    }

    private async void OnModeAutoClick(object sender, RoutedEventArgs e) => await SetModeAsync(DriveMode.Auto);
    private async void OnModeManualClick(object sender, RoutedEventArgs e) => await SetModeAsync(DriveMode.Manual);
    private async void OnModeRecordOnlyClick(object sender, RoutedEventArgs e) => await SetModeAsync(DriveMode.RecordOnly);

    private Task SetModeAsync(string mode) =>
        SendAsync(car => ControlCodec.SetMode(car.NextId(), mode), "モード " + mode);

    // Clicking the image takes keyboard focus away from the text boxes so the keys drive.
    private void OnImageClick(object sender, MouseButtonEventArgs e) => ImageBorder.Focus();

    // --- manual driving (docs 6.2) ----------------------------------------------------

    /// <summary>The pad, or the camera image (scrolling there drives too, so one can watch while driving).</summary>
    private bool OverDriveSurface() => DrivePad.IsMouseOver || ImageBorder.IsMouseOver;

    // Keys: ← → steer, ↑ ↓ drive while held, Space stops.  Not while typing in a text box.
    private void OnKey(object sender, KeyEventArgs e)
    {
        if (!_manualMode) return;
        if (e.OriginalSource is System.Windows.Controls.TextBox || e.OriginalSource is System.Windows.Controls.ComboBox) return;
        ManualKey key;
        switch (e.Key)
        {
            case Key.Left: key = ManualKey.Left; break;
            case Key.Right: key = ManualKey.Right; break;
            case Key.Up: key = ManualKey.Forward; break;
            case Key.Down: key = ManualKey.Reverse; break;
            case Key.Space:
                if (e.IsDown) StopManual(null);
                e.Handled = true;
                return;
            default: return;
        }
        e.Handled = true;
        if (e.IsRepeat) return;
        _manual.Key(key, e.IsDown);
        ManualTick();
    }

    // Pad: press and drag (mouse or touchpad); releasing stops.  Right or middle click stops.
    private void OnPadMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_manualMode) return;
        e.Handled = true;
        if (e.ChangedButton != MouseButton.Left)
        {
            StopManual(null);
            return;
        }
        DrivePad.Focus();
        DrivePad.CaptureMouse();
        var (x, y) = PadPosition(e.GetPosition(DrivePad));
        _manual.PadDown(x, y);
        ManualTick();
    }

    private void OnPadMouseMove(object sender, MouseEventArgs e)
    {
        if (!_manual.Dragging) return;
        var (x, y) = PadPosition(e.GetPosition(DrivePad));
        _manual.PadMove(x, y);
        ManualTick();
    }

    private void OnPadMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        DrivePad.ReleaseMouseCapture();   // LostMouseCapture releases the pad
        e.Handled = true;
    }

    private void OnPadLostCapture(object sender, MouseEventArgs e)
    {
        if (!_manual.Dragging) return;
        _manual.PadUp();
        ManualTick();
    }

    // Scrolling over the pad or the image: up/down sets the speed, Shift + wheel steers like a sideways scroll.
    private void OnDriveWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_manualMode) return;
        e.Handled = true;   // the right column must not scroll away under the pointer
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _manual.HorizontalWheel(-e.Delta, _clock.ElapsedMilliseconds);
        else _manual.Wheel(e.Delta, _clock.ElapsedMilliseconds);
        ManualTick();
    }

    private void OnManualStopClick(object sender, RoutedEventArgs e) => StopManual(null);

    /// <summary>Pad coordinates −1..+1 (x to the right, y up) of a point in the pad.</summary>
    private (double X, double Y) PadPosition(Point p)
    {
        var w = Math.Max(1.0, DrivePad.ActualWidth);
        var h = Math.Max(1.0, DrivePad.ActualHeight);
        return (p.X / w * 2.0 - 1.0, 1.0 - p.Y / h * 2.0);
    }

    private void StopManual(string? why)
    {
        if (!_manualMode) return;
        var moving = _manual.Command(_clock.ElapsedMilliseconds).DrivePwm != 0;
        _manual.Stop();
        DrivePad.ReleaseMouseCapture();
        if (why is not null && moving) _vm.AddLog("手動操作: " + why);
        ManualTick();
    }

    /// <summary>Every 50 ms and after every input: show the command and send it when it changed.</summary>
    private void ManualTick()
    {
        if (_manualSender.Tick())
        {
            _manual.Stop();
            DrivePad.ReleaseMouseCapture();
            _vm.AddLog("手動操作: アプリの処理が一時的に止まったため、車を停止しました（キー・パッドを操作し直してください）");
        }
        if (!_manualMode)
        {
            DrawPad(0, 0, false);
            return;
        }
        var cmd = _manual.Command(_clock.ElapsedMilliseconds);
        var how = cmd.Source switch
        {
            ManualSource.Pad => "パッド",
            ManualSource.Keys => "キー",
            ManualSource.Scroll => "スクロール",
            _ => "",
        };
        var setPoint = _manual.SetPoint != 0 && cmd.Source != ManualSource.Pad ? $"　設定速度 {_manual.SetPoint}" : "";
        var estop = _vm.EStop.StartsWith("作動中", StringComparison.Ordinal) ? "非常停止中のため車は動きません（「非常停止解除」）　" : "";
        _vm.ManualStatus = estop + DescribeCommand(cmd.Steer, cmd.SteerPwm, cmd.DriveDir, cmd.DrivePwm) + (how.Length > 0 ? $"（{how}）" : "") + setPoint;
        DrawPad(cmd.SignedSteer, cmd.SignedDrive, true);
        var key = (cmd.Steer, cmd.SteerPwm, cmd.DriveDir, cmd.DrivePwm);
        if (_car is { } car && _manualSender.IsDue(key)) _ = SendManualAsync(car, key);
    }

    private async Task SendManualAsync(CarConnection car, (int Steer, int SteerPwm, int DriveDir, int DrivePwm) c)
    {
        if (await _manualSender.SendAsync(car, c)) ManualTick();   // the inputs may have moved on while the request was out
    }

    /// <summary>The marker on the pad shows the command being sent (steering zone, drive height).</summary>
    private void DrawPad(int steer, int drive, bool enabled)
    {
        var w = DrivePad.ActualWidth;
        var h = DrivePad.ActualHeight;
        if (w <= 0 || h <= 0) return;
        PadMarker.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled) return;
        var max = Math.Max(1, _manual.MaxDrive);
        var a = Math.Min(1.0, Math.Abs(drive) / (double)max);
        var y = drive == 0 ? 0.0 : Math.Sign(drive) * (ManualInput.DriveDeadZone + a * (1.0 - ManualInput.DriveDeadZone));
        var x = steer * (1.0 + ManualInput.SteerEnter) / 2.0;   // middle of the left / right zone
        System.Windows.Controls.Canvas.SetLeft(PadMarker, (x + 1.0) / 2.0 * w - PadMarker.Width / 2.0);
        System.Windows.Controls.Canvas.SetTop(PadMarker, (1.0 - y) / 2.0 * h - PadMarker.Height / 2.0);
    }

    // --- versions (list / push / activate / rollback / delete) ------------------

    private async Task RefreshVersionsAsync()
    {
        var car = _car;
        if (car is null) return;
        try
        {
            var r = await car.RequestAsync(ControlCodec.ListVersions(car.NextId()), CancellationToken.None);
            if (!r.Ok || r.Result is not JsonElement result)
            {
                _vm.AddLog("版の一覧: 拒否 (" + r.Error + ")");
                return;
            }
            var selected = _vm.SelectedVersion?.Name;
            _vm.InstalledVersions.Clear();
            _installed = new List<InstalledVersion>();
            _currentLogic = GetNested(result, "current", "logic") ?? "";
            _currentPack = GetNested(result, "current", "pack") ?? "";
            _previousLogic = GetNested(result, "previous", "logic") ?? "";
            _previousPack = GetNested(result, "previous", "pack") ?? "";
            foreach (var (kind, key) in new[] { ("logic", "logic"), ("pack", "packs") })
            {
                var current = kind == "logic" ? _currentLogic : _currentPack;
                var previous = kind == "logic" ? _previousLogic : _previousPack;
                if (!result.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                foreach (var v in arr.EnumerateArray())
                {
                    var name = CarConnection.GetString(v, "name") ?? "";
                    var verified = v.TryGetProperty("verified", out var ok) && ok.ValueKind == JsonValueKind.True;
                    var id = CarConnection.GetString(v, "id") ?? "";
                    var version = CarConnection.GetString(v, "version") ?? "";
                    var logic = kind == "pack" ? CarConnection.GetString(v, "logic") ?? "" : "";
                    _installed.Add(new InstalledVersion(kind, name, id, version, verified, logic));
                    _vm.InstalledVersions.Add(new VersionRow
                    {
                        Kind = kind,
                        Name = name,
                        Id = id,
                        Logic = logic,
                        Version = version,
                        Verified = verified,
                        Error = CarConnection.GetString(v, "error") ?? "",
                        IsCurrent = name == current,
                        IsPrevious = name == previous,
                        Description = CarConnection.GetString(v, "description") ?? "",
                        Capabilities = GetStringList(v, "capabilities"),
                        Scenarios = GetStringList(v, "scenarios"),
                        Parent = CarConnection.GetString(v, "parent") ?? "",
                    });
                }
            }
            _vm.SelectedVersion = _vm.InstalledVersions.FirstOrDefault(x => x.Name == selected);
        }
        catch (Exception ex)
        {
            _vm.AddLog("版の一覧: 失敗 (" + ex.Message + ")");
        }
    }

    private static string? GetNested(JsonElement e, string outer, string inner) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(outer, out var o) ? CarConnection.GetString(o, inner) : null;

    private async void OnVersionsRefreshClick(object sender, RoutedEventArgs e) => await RefreshVersionsAsync();

    private async void OnPushClick(object sender, RoutedEventArgs e)
    {
        var car = _car;
        if (car is null || _pushing) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "車に送るロジック／データのフォルダ（manifest.json を含む）" };
        if (dialog.ShowDialog(this) != true) return;
        var directory = dialog.FolderName;
        VersionPush.Plan plan;
        try
        {
            plan = VersionPush.Prepare(directory);
        }
        catch (Exception ex)
        {
            _vm.AddLog("送信前の検証に失敗: " + ex.Message);
            _vm.PushStatus = "検証失敗: " + ex.Message;
            return;
        }
        _pushing = true;
        _vm.PushStatus = $"送信中 {plan.Kind} {plan.DirectoryName} (0 / {plan.TotalBytes} バイト)";
        _vm.AddLog($"送信開始: {plan.Kind} {plan.DirectoryName} ({plan.Files.Count} ファイル, {plan.TotalBytes} バイト)");
        var progress = new Progress<long>(sent => _vm.PushStatus = $"送信中 {plan.Kind} {plan.DirectoryName} ({sent} / {plan.TotalBytes} バイト)");
        try
        {
            await VersionPush.PushAsync(directory, plan, car.RequestAsync, car.NextId, progress, CancellationToken.None);
            _vm.PushStatus = $"送信完了: {plan.Kind} {plan.DirectoryName}（「有効化」で切り替え）";
            _vm.AddLog("送信完了: " + plan.DirectoryName);
            await RefreshVersionsAsync();
            _vm.SelectedVersion = _vm.InstalledVersions.FirstOrDefault(x => x.Name == plan.DirectoryName);
        }
        catch (Exception ex)
        {
            _vm.PushStatus = "送信失敗: " + ex.Message;
            _vm.AddLog("送信失敗: " + ex.Message);
        }
        finally
        {
            _pushing = false;
        }
    }

    private async void OnActivateClick(object sender, RoutedEventArgs e)
    {
        var v = _vm.SelectedVersion;
        if (v is null) { _vm.AddLog("有効化: 一覧から版を選んでください"); return; }
        if (v.IsCurrent) { _vm.AddLog("有効化: " + v.Name + " は使用中です"); return; }
        await ActivateAsync(v.Kind, v.Name);
    }

    /// <summary>Activates one version, bringing the other half along when it belongs to another logic (docs 6.2).</summary>
    private async Task ActivateAsync(string kind, string name)
    {
        var selected = _installed.FirstOrDefault(x => x.Kind == kind && x.DirectoryName == name);
        if (selected is null) { _vm.AddLog("有効化: " + name + " が一覧にありません（一覧更新）"); return; }
        var step = ActivationPlanner.Plan(selected, _installed, _currentLogic, _currentPack);
        if (step.Error is not null) { _vm.AddLog("有効化: " + step.Error); return; }
        if (step.IsPair)
        {
            _vm.AddLog("有効化: " + step.Note);
            await SendAsync(car => ControlCodec.ActivatePair(car.NextId(), step.Logic!, step.Pack!), $"有効化 {step.Logic} + {step.Pack}");
        }
        else
        {
            await SendAsync(car => ControlCodec.Activate(car.NextId(), step.Kind!, step.Name!), "有効化 " + step.Name);
        }
        await RefreshVersionsAsync();
    }

    private async void OnRollbackLogicClick(object sender, RoutedEventArgs e) => await RollbackAsync("logic", "ロジックを戻す");

    private async void OnRollbackPackClick(object sender, RoutedEventArgs e) => await RollbackAsync("pack", "データを戻す");

    private async Task RollbackAsync(string kind, string what)
    {
        if (ActivationPlanner.RollbackNeedsBoth(kind, _installed, _currentLogic, _currentPack, _previousLogic, _previousPack))
        {
            _vm.AddLog($"{what}: 直前の版は別のロジック用なので、ロジックとデータの両方を直前の版（{_previousLogic} + {_previousPack}）に戻します");
            await SendAsync(car => ControlCodec.RollbackBoth(car.NextId()), "ロジックとデータを戻す");
        }
        else
        {
            await SendAsync(car => ControlCodec.Rollback(car.NextId(), kind), what);
        }
        await RefreshVersionsAsync();
    }

    // "Send my program": a folder with drive.py becomes a pack for py_drive, is sent and activated (docs 3.12).
    private async void OnPushProgramClick(object sender, RoutedEventArgs e)
    {
        var car = _car;
        if (car is null || _pushing) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "自分の走行プログラム（drive.py）のあるフォルダ" };
        if (dialog.ShowDialog(this) != true) return;
        var folder = dialog.FolderName;
        ProgramPack.Result prepared;
        VersionPush.Plan plan;
        try
        {
            var staging = Path.Combine(Path.GetTempPath(), "RumiCarDriveManager", "programs");
            prepared = ProgramPack.Prepare(folder, staging, DateTime.Now);
            plan = VersionPush.Prepare(prepared.StagingDirectory);
        }
        catch (Exception ex)
        {
            _vm.AddLog("プログラムの送信準備に失敗: " + ex.Message);
            _vm.PushStatus = "送信不可: " + ex.Message;
            return;
        }
        _pushing = true;
        _vm.PushStatus = $"送信中 {plan.DirectoryName}";
        _vm.AddLog($"プログラムを送信します: {folder} → {plan.DirectoryName}（{string.Join(", ", prepared.Files)}）");
        try
        {
            await VersionPush.PushAsync(prepared.StagingDirectory, plan, car.RequestAsync, car.NextId, null, CancellationToken.None);
            _vm.PushStatus = $"送信完了: {plan.DirectoryName}";
            await RefreshVersionsAsync();
            _vm.SelectedVersion = _vm.InstalledVersions.FirstOrDefault(x => x.Name == plan.DirectoryName);
            await ActivateAsync("pack", plan.DirectoryName);
            _vm.AddLog("プログラムの print() の出力とエラーは車のログに記録されます（ssh で sudo journalctl -u rumicar-core -f）。「自動」で走行を開始します");
        }
        catch (Exception ex)
        {
            _vm.PushStatus = "送信失敗: " + ex.Message;
            _vm.AddLog("プログラムの送信失敗: " + ex.Message);
        }
        finally
        {
            _pushing = false;
        }
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var v = _vm.SelectedVersion;
        if (v is null) { _vm.AddLog("削除: 一覧から版を選んでください"); return; }
        if (v.IsCurrent || v.IsPrevious) { _vm.AddLog("削除: 使用中または直前の版は削除できません"); return; }
        if (MessageBox.Show(this, $"{v.Kind} {v.Name} を車から削除します。よろしいですか？", "削除の確認", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await SendAsync(car => ControlCodec.DeleteVersion(car.NextId(), v.Kind, v.Name), "削除 " + v.Name);
        await RefreshVersionsAsync();
    }

    // --- recording ------------------------------------------------------------

    private void OnRecordClick(object sender, RoutedEventArgs e)
    {
        if (_session is not null) StopRecording();
        else StartRecording();
    }

    /// <summary>Opens a new session folder; frames are written from the next one received.</summary>
    private void StartRecording()
    {
        if (_session is not null) return;
        try
        {
            var dataRoot = _vm.DataRoot.Trim();
            var started = DateTimeOffset.Now;
            var info = BuildSessionInfo();
            var session = new SessionWriter(dataRoot, _vm.CarName.Trim(), started, info);
            lock (_sessionLock) _session = session;
            _lastSessionDirectory = session.Directory;
            _vm.Recording = true;
            _vm.RecordingStatus = "収録中: " + session.Directory + (info.Scenario.Length > 0 ? "　シナリオ: " + info.Scenario : "");
            RecordButton.Content = "収録停止";
            _vm.AddLog("収録開始: " + session.Directory + (info.Scenario.Length > 0 ? "（シナリオ: " + info.Scenario + "）" : "（シナリオ未設定）"));
            try
            {
                ScenarioHistory.RecordUse(dataRoot, info.Scenario, started);
                LoadScenarioHistory();
                _vm.Scenario = info.Scenario;   // the list reload clears the editable text
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _vm.AddLog("シナリオ一覧（scenarios.json）の更新に失敗: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            _vm.RecordingStatus = "収録不可: " + ex.Message;
            _vm.AddLog("収録の開始に失敗: " + ex.Message);
        }
    }

    private void StopRecording()
    {
        SessionWriter? s;
        lock (_sessionLock)
        {
            s = _session;
            _session = null;
        }
        if (s is null) return;
        try
        {
            s.Dispose();
        }
        catch (Exception ex)
        {
            _vm.AddLog("収録の終了処理に失敗: " + ex.Message);
        }
        _vm.Recording = false;
        _vm.RecordingStatus = $"停止（直前の収録: {s.FramesWritten} フレーム、画像 {s.ImagesWritten} 枚）";
        RecordButton.Content = "収録開始";
        _vm.AddLog($"収録停止: {s.FramesWritten} フレーム（画像 {s.ImagesWritten} 枚）, 欠落 {s.SequenceGaps} 回");
    }

    // --- video from a recorded session (docs 6.4) ------------------------------

    private async void OnVideoClick(object sender, RoutedEventArgs e)
    {
        if (_makingVideo) return;
        var sessionsRoot = Path.Combine(_vm.DataRoot.Trim(), "sessions");
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "動画にする収録フォルダ（meta.jsonl と frames を含む）",
            InitialDirectory = _lastSessionDirectory is not null && Directory.Exists(_lastSessionDirectory) ? _lastSessionDirectory
                             : Directory.Exists(sessionsRoot) ? sessionsRoot : _vm.DataRoot.Trim(),
        };
        if (dialog.ShowDialog(this) != true) return;
        var directory = dialog.FolderName;
        if (directory == _session?.Directory)
        {
            _vm.AddLog("動画: 収録中のフォルダは選択不可。収録を停止してから作成してください");
            return;
        }
        _makingVideo = true;
        VideoButton.IsEnabled = false;
        _vm.VideoStatus = "作成中… " + directory;
        var progress = new Progress<int>(p => _vm.VideoStatus = $"作成中… {p}%");
        try
        {
            var result = await Task.Run(() => SessionVideo.Build(directory, new SessionVideo.Options(), progress));
            var files = string.Join(", ", result.Files.Select(Path.GetFileName));
            _vm.VideoStatus = $"作成完了: {files}（{result.DurationSeconds:F1} 秒、{result.FramesUsed} フレーム使用、{result.FramesRepeated} フレーム保持、{result.FramesSkipped} フレーム省略）";
            _vm.AddLog($"動画作成: {result.Files[0]}" + (result.Files.Count > 1 ? $" ほか {result.Files.Count - 1} 本" : "") +
                       $"（{result.Width}x{result.Height}、{result.DurationSeconds:F1} 秒、使用 {result.FramesUsed}、保持 {result.FramesRepeated}、省略 {result.FramesSkipped}、ファイル欠落 {result.FramesMissingFile}）");
        }
        catch (Exception ex)
        {
            _vm.VideoStatus = "作成失敗: " + ex.Message;
            _vm.AddLog("動画の作成に失敗: " + ex.Message);
        }
        finally
        {
            _makingVideo = false;
            VideoButton.IsEnabled = true;
        }
    }
}
