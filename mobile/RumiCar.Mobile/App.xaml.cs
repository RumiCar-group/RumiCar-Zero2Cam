using System.Reflection;
using RumiCar.Mobile.Core;
using RumiCar.Protocol;

namespace RumiCar.Mobile;

public partial class App : Application
{
    /// <summary>The release number (X.Y.Z from the tag), or X.Y.Z+g&lt;commit&gt; for a build that is not a release (docs 7.3).</summary>
    public static readonly string Version =
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    private readonly DriveSession _session;
    private readonly IDispatcherTimer _timer;

    public App()
    {
        InitializeComponent();
        var state = LoadState();
        _session = new DriveSession(state, new CarNetwork(), MainThread.BeginInvokeOnMainThread, Version)
        {
            ConnectHint = CarNetwork.ConnectHint,
            DataRoot = DataFolder.Open(),
        };
        state.PropertyChanged += (_, e) =>
        {
            SaveState(state, e.PropertyName);
            if (e.PropertyName == nameof(DriveState.Phase)) DeviceDisplay.Current.KeepScreenOn = !state.Idle;
        };
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = DriveSession.TickInterval;
        _timer.Tick += (_, _) => _session.Tick();
        _timer.Start();
    }

    /// <summary>
    /// The session outlives the window: Android may close the window and make
    /// another one in the same process (the back gesture, then the icon).
    /// </summary>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var page = new MainPage(_session);
        var window = new Window(page);
        window.Created += async (_, _) => await _session.ResumeAsync();
        window.Resumed += async (_, _) => await _session.ResumeAsync();
        window.Deactivated += (_, _) => _session.Deactivated();
        window.Stopped += async (_, _) => await _session.SuspendAsync();
        window.Destroying += (_, _) => page.Detach();
        return window;
    }

    // What the user set on the phone; everything else belongs to the car and comes from it.
    private static DriveState LoadState() => new()
    {
        Host = Preferences.Default.Get(nameof(DriveState.Host), CarDefaults.Host),
        Ssid = Preferences.Default.Get(nameof(DriveState.Ssid), CarDefaults.Ssid),
        JoinWifi = Preferences.Default.Get(nameof(DriveState.JoinWifi), true),
        ShowImage = Preferences.Default.Get(nameof(DriveState.ShowImage), true),
        ShowOverlay = Preferences.Default.Get(nameof(DriveState.ShowOverlay), true),
        AutoRecord = Preferences.Default.Get(nameof(DriveState.AutoRecord), false),
        Scenario = Preferences.Default.Get(nameof(DriveState.Scenario), ""),
        // Not a setting, but it has to outlive the application: the system may end it in the background.
        EStopRequested = Preferences.Default.Get(nameof(DriveState.EStopRequested), false),
    };

    private static void SaveState(DriveState state, string? name)
    {
        switch (name)
        {
            case nameof(DriveState.Host): Preferences.Default.Set(name, state.Host); break;
            case nameof(DriveState.Ssid): Preferences.Default.Set(name, state.Ssid); break;
            case nameof(DriveState.JoinWifi): Preferences.Default.Set(name, state.JoinWifi); break;
            case nameof(DriveState.ShowImage): Preferences.Default.Set(name, state.ShowImage); break;
            case nameof(DriveState.AutoRecord): Preferences.Default.Set(name, state.AutoRecord); break;
            case nameof(DriveState.Scenario): Preferences.Default.Set(name, state.Scenario); break;
            case nameof(DriveState.ShowOverlay): Preferences.Default.Set(name, state.ShowOverlay); break;
            case nameof(DriveState.EStopRequested): Preferences.Default.Set(name, state.EStopRequested); break;
        }
    }
}
