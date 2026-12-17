using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using RumiCar.Protocol;
using RumiCar.Protocol.Control;

namespace RumiCar.Mobile.Core;

public enum LinkPhase { Disconnected, Connecting, Connected, Reconnecting }

/// <summary>State shown on the screens.  Changed on the UI thread only.</summary>
public sealed class DriveState : INotifyPropertyChanged
{
    public const int MaxLogLines = 500;

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _host = CarDefaults.Host;
    private string _ssid = CarDefaults.Ssid;
    private bool _joinWifi = true;
    private LinkPhase _phase;
    private string _connectionState = "切断";
    private string _mode = "";
    private bool _estopActive;
    private bool _estopRequested;
    private string _estop = "-";
    private string _logicState = "-";
    private string _tof = "- / - / -";
    private string _command = "-";
    private string _logicCommand = "-";
    private string _versions = "-";
    private string _packInfo = "-";
    private string _packCapabilities = "-";
    private string _packScenarios = "-";
    private string _power = "-";
    private string _startupMode = "-";
    private string _detections = "-";
    private string _car = "-";
    private int _frames;
    private int _images;
    private bool _showImage = true;
    private bool _showOverlay = true;
    private bool _manualEnabled;
    private string _manualStatus = "手動モードで操作可能";
    private int _manualMaxDrive = 153;
    private int _autoLimit = RumiCarApi.PwmMax;
    private int _manualAccel = DriveSettings.DefaultManualAccel;
    private bool _padSteerStrength;
    private bool _driveSettingsEnabled;
    private string _driveSettingsNote = "接続時に車の設定値を取得します";
    private bool _autoRecord;
    private bool _recording;
    private string _recordingStatus = "停止";
    private string _scenario = "";
    private string _note = "";
    private string _pushStatus = "";
    private bool _changingVersions;
    private string _linkNote = "";
    private string _linkNoteDetail = "";

    /// <summary>The car's address.</summary>
    public string Host { get => _host; set => Set(ref _host, value); }
    /// <summary>The car's access point.</summary>
    public string Ssid { get => _ssid; set => Set(ref _ssid, value); }
    /// <summary>Put the phone on the car's access point when connecting (off: the phone's Wi-Fi is left as it is).</summary>
    public bool JoinWifi { get => _joinWifi; set => Set(ref _joinWifi, value); }

    public LinkPhase Phase
    {
        get => _phase;
        set
        {
            if (!Set(ref _phase, value)) return;
            OnPropertyChanged(nameof(Connected));
            OnPropertyChanged(nameof(Idle));
            OnPropertyChanged(nameof(InUse));
            OnPropertyChanged(nameof(CanClearEStop));
            OnPropertyChanged(nameof(ConnectText));
            OnPropertyChanged(nameof(CanChangeVersions));
        }
    }
    public bool Connected => _phase == LinkPhase.Connected;
    /// <summary>Neither connected nor connecting: the address can be changed.</summary>
    public bool Idle => _phase == LinkPhase.Disconnected;
    /// <summary>Connected, or connecting again after a loss: 「非常停止」 can be pressed.</summary>
    public bool InUse => _phase is LinkPhase.Connected or LinkPhase.Reconnecting;
    public string ConnectText => _phase switch
    {
        LinkPhase.Disconnected => "接続",
        LinkPhase.Connected => "切断",
        _ => "中止",
    };
    public string ConnectionState { get => _connectionState; set => Set(ref _connectionState, value); }

    /// <summary>Driving mode as the car names it (<see cref="DriveMode"/>), "" when not connected.</summary>
    public string Mode
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, value)) return;
            OnPropertyChanged(nameof(ModeText));
            OnPropertyChanged(nameof(IsAuto));
            OnPropertyChanged(nameof(IsManual));
            OnPropertyChanged(nameof(IsRecordOnly));
        }
    }
    public string ModeText => Words.Mode(_mode);
    public bool IsAuto => _mode == DriveMode.Auto;
    public bool IsManual => _mode == DriveMode.Manual;
    public bool IsRecordOnly => _mode == DriveMode.RecordOnly;

    /// <summary>The car is in the emergency stop.</summary>
    public bool EStopActive { get => _estopActive; set { if (Set(ref _estopActive, value)) OnPropertyChanged(nameof(EStopText)); } }
    /// <summary>「非常停止」 was pressed, and 「解除」 not since.</summary>
    public bool EStopRequested { get => _estopRequested; set { if (Set(ref _estopRequested, value)) { OnPropertyChanged(nameof(EStopText)); OnPropertyChanged(nameof(CanClearEStop)); } } }
    /// <summary>Without a connection an e-stop that waits to be sent can be taken back.</summary>
    public bool CanClearEStop => Connected || _estopRequested;
    /// <summary>The words on the button, which is always in sight.</summary>
    public string EStopText => _estopActive ? "非常停止中" : _estopRequested ? "停止を送信待ち" : "非常停止";
    public string EStop { get => _estop; set => Set(ref _estop, value); }
    public string LogicState { get => _logicState; set => Set(ref _logicState, value); }
    public string Tof { get => _tof; set => Set(ref _tof, value); }
    /// <summary>What went to the motors, as RumiCar library calls.</summary>
    public string Command { get => _command; set => Set(ref _command, value); }
    /// <summary>What the logic decided, also when it is not driving.</summary>
    public string LogicCommand { get => _logicCommand; set => Set(ref _logicCommand, value); }
    public string Versions { get => _versions; set => Set(ref _versions, value); }
    public string PackInfo { get => _packInfo; set => Set(ref _packInfo, value); }
    public string PackCapabilities { get => _packCapabilities; set => Set(ref _packCapabilities, value); }
    public string PackScenarios { get => _packScenarios; set => Set(ref _packScenarios, value); }
    public string Power { get => _power; set => Set(ref _power, value); }
    public string StartupMode { get => _startupMode; set => Set(ref _startupMode, value); }
    public string Detections { get => _detections; set => Set(ref _detections, value); }
    /// <summary>The connected car: its name and core version.</summary>
    public string Car { get => _car; set => Set(ref _car, value); }
    public int Frames { get => _frames; set { if (Set(ref _frames, value)) OnPropertyChanged(nameof(FramesText)); } }
    public int Images { get => _images; set { if (Set(ref _images, value)) OnPropertyChanged(nameof(FramesText)); } }
    public string FramesText => $"{_frames}（画像付き {_images}）";

    public bool ShowImage { get => _showImage; set => Set(ref _showImage, value); }
    public bool ShowOverlay { get => _showOverlay; set => Set(ref _showOverlay, value); }

    /// <summary>Connected and in manual mode: the pad drives.</summary>
    public bool ManualEnabled { get => _manualEnabled; set => Set(ref _manualEnabled, value); }
    public string ManualStatus { get => _manualStatus; set => Set(ref _manualStatus, value); }

    // The drive settings the car keeps (docs 3.4, 5.2).
    public int ManualMaxDrive { get => _manualMaxDrive; set => Set(ref _manualMaxDrive, Math.Clamp(value, ManualInput.MinMaxDrive, RumiCarApi.PwmMax)); }
    public int AutoLimit { get => _autoLimit; set => Set(ref _autoLimit, Math.Clamp(value, 0, RumiCarApi.PwmMax)); }
    public int ManualAccel
    {
        get => _manualAccel;
        set { if (Set(ref _manualAccel, Math.Clamp(value, 0, DriveSettings.AccelMax))) OnPropertyChanged(nameof(ManualAccelText)); }
    }
    public string ManualAccelText => DriveSettings.AccelText(_manualAccel);
    public bool PadSteerStrength { get => _padSteerStrength; set => Set(ref _padSteerStrength, value); }
    public bool DriveSettingsEnabled { get => _driveSettingsEnabled; set => Set(ref _driveSettingsEnabled, value); }
    public string DriveSettingsNote { get => _driveSettingsNote; set => Set(ref _driveSettingsNote, value); }

    /// <summary>Start a recording with every connection.  Off at first: a phone has less room than a PC.</summary>
    public bool AutoRecord { get => _autoRecord; set => Set(ref _autoRecord, value); }
    public bool Recording { get => _recording; set { if (Set(ref _recording, value)) OnPropertyChanged(nameof(RecordText)); } }
    public string RecordText => _recording ? "収録停止" : "収録開始";
    public string RecordingStatus { get => _recordingStatus; set => Set(ref _recordingStatus, value); }
    /// <summary>Scenario name written into the next recording's session.json.</summary>
    public string Scenario { get => _scenario; set => Set(ref _scenario, value); }
    public string Note { get => _note; set => Set(ref _note, value); }

    /// <summary>The logics and packs on the car.</summary>
    public ObservableCollection<VersionItem> InstalledVersions { get; } = new();
    public string PushStatus { get => _pushStatus; set => Set(ref _pushStatus, value); }
    /// <summary>A version is being sent, activated or deleted: one at a time.</summary>
    public bool ChangingVersions { get => _changingVersions; set { if (Set(ref _changingVersions, value)) OnPropertyChanged(nameof(CanChangeVersions)); } }
    public bool CanChangeVersions => Connected && !_changingVersions;

    /// <summary>Why the last connection was lost, in one line ("" = no loss yet).</summary>
    public string LinkNote { get => _linkNote; set { if (Set(ref _linkNote, value)) OnPropertyChanged(nameof(HasLinkNote)); } }
    public bool HasLinkNote => _linkNote.Length > 0;
    public string LinkNoteDetail { get => _linkNoteDetail; set => Set(ref _linkNoteDetail, value); }

    /// <summary>The log, newest line first (a phone shows only a few lines).</summary>
    public ObservableCollection<string> Log { get; } = new();

    public void AddLog(string line)
    {
        Log.Insert(0, $"{DateTime.Now:HH:mm:ss} {line}");
        while (Log.Count > MaxLogLines) Log.RemoveAt(Log.Count - 1);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>The car's words in Japanese, as the PC's drive manager shows them.</summary>
public static class Words
{
    public static string Mode(string mode) => mode switch
    {
        DriveMode.Auto => "自動",
        DriveMode.Manual => "手動",
        DriveMode.RecordOnly => "収録のみ",
        "" => "-",
        _ => mode,
    };

    public static string EStopReason(string reason) => reason switch
    {
        "request" => "アプリからの要求",
        "heartbeat" => "heartbeat 途絶",
        "disconnected" => "手動モード中に切断",
        "" => "-",
        _ => reason,
    };

    /// <summary>"SIGNAL_STOP（赤信号で停止）" for the states of the shipped logics, the bare name for others.</summary>
    public static string State(string name)
    {
        var text = Capability.DescribeState(name);
        return text.Length > 0 ? $"{name}（{text}）" : name;
    }
}
