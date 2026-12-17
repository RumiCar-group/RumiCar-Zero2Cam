using System.Net;
using Android.Content;
using Android.Net;
using Android.Net.Wifi;
using RumiCar.Mobile.Core;
using RumiCar.Protocol.Link;

namespace RumiCar.Mobile;

/// <summary>
/// Android: a Wi-Fi without internet, like the car's access point, does not
/// become the default network, so connections to the car would go out over the
/// mobile network.  The application's connections are therefore bound to the
/// car's Wi-Fi: one the phone is already on (it has a route to the car), or one
/// asked for with WifiNetworkSpecifier (the system shows its own dialog).
/// </summary>
internal sealed class CarNetwork : ICarNetwork
{
    public const string ConnectHint = "";

    /// <summary>The user may need a while for the system's dialog; after that the system itself gives up.</summary>
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(40);

    /// <summary>The networks there are come at once; a little longer for one that is just being joined.</summary>
    private static readonly TimeSpan LookTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly ConnectivityManager _manager =
        (ConnectivityManager)Android.App.Application.Context.GetSystemService(Context.ConnectivityService)!;
    private readonly object _lock = new();
    private Callback? _callback;   // registered while the car's network is asked for or used
    private Callback? _beside;     // while one is asked for: watches for the phone joining the car's Wi-Fi by itself
    private Network? _bound;
    private string _ssid = "";
    private bool _usersOwn;        // the car's Wi-Fi was joined in the system's settings, not asked for from here

    public bool Watched { get { lock (_lock) return _bound is not null; } }
    public event Action<PcWifiEvent>? Changed;

    public async Task<NetworkJoin> JoinAsync(string ssid, string host, bool mayAsk, CancellationToken ct)
    {
        lock (_lock)
        {
            // A network that is gone has no capabilities any more, whether its loss has been reported or not.
            if (_bound is not null && ssid == _ssid && _manager.GetNetworkCapabilities(_bound) is not null) return new NetworkJoin(true, "");
        }
        LookAgain();
        _ssid = ssid;
        var car = IPAddress.TryParse(host, out var address) ? Java.Net.InetAddress.GetByAddress(address.GetAddressBytes()) : null;
        if (car is not null)
        {
            // A Wi-Fi that the phone is already on and that has the car's address in its own subnet.  The callback
            // tells the networks there are now, and goes on to tell the loss of the one that is used.  "Internet" is what a
            // Wi-Fi joined by the phone claims, with or without it; one given to a request from here (still closing) does not.
            var watch = new Callback(this, car);
            lock (_lock) _callback = watch;
            _manager.RegisterNetworkCallback(new NetworkRequest.Builder().AddTransportType(TransportType.Wifi)!.AddCapability(NetCapability.Internet)!.Build()!, watch);
            await Task.WhenAny(watch.Result.Task, Task.Delay(LookTimeout, ct));
            if (watch.Result.Task.IsCompleted)
            {
                _usersOwn = true;
                return new NetworkJoin(true, "スマホは車の Wi-Fi に接続しています");
            }
            Drop();
            ct.ThrowIfCancellationRequested();
        }
        // The phone knows this Wi-Fi and returns to it by itself.  The system's dialog would cover the page meanwhile, and stay
        // there with a message when the phone has returned: it comes only when the user presses 「接続」 again.
        if (_usersOwn) return NotJoined("スマホが車の Wi-Fi に戻るのを待っています（戻らないときは、スマホの設定でつなぐか、「中止」の後に「接続」を押してください）");
        if (!mayAsk) return NotJoined("");
        if (ssid.Length == 0) return NotJoined("車の Wi-Fi の名前（SSID）が設定されていません");

        var specifier = new WifiNetworkSpecifier.Builder().SetSsid(ssid).Build();
        var request = new NetworkRequest.Builder().AddTransportType(TransportType.Wifi)!.SetNetworkSpecifier(specifier)!.Build()!;
        var callback = new Callback(this, null);
        // Meanwhile the phone may join the car's Wi-Fi by itself, or the user in the settings: the request, and with it the
        // system's dialog, is withdrawn then.
        var beside = car is null ? null : new Callback(this, car);
        lock (_lock)
        {
            _callback = callback;
            _beside = beside;
        }
        _manager.RequestNetwork(request, callback, (int)JoinTimeout.TotalMilliseconds);
        if (beside is not null)
            _manager.RegisterNetworkCallback(new NetworkRequest.Builder().AddTransportType(TransportType.Wifi)!.AddCapability(NetCapability.Internet)!.Build()!, beside);
        try
        {
            if (beside is not null) await Task.WhenAny(callback.Result.Task, beside.Result.Task).WaitAsync(ct);
            else await callback.Result.Task.WaitAsync(ct);
            if (Settle(beside))
            {
                _usersOwn = true;
                return new NetworkJoin(true, "スマホは車の Wi-Fi に接続しています");
            }
            if (callback.Result.Task is { IsCompletedSuccessfully: true, Result: true }) return new NetworkJoin(true, $"スマホを車の Wi-Fi（{ssid}）に接続しました");
        }
        catch (System.OperationCanceledException)
        {
            Drop();
            throw;
        }
        Drop();
        return NotJoined($"車の Wi-Fi（{ssid}）に接続できません（見つからない、または接続の確認で許可されませんでした）");
    }

    /// <summary>One of the two callbacks of a request stays, the one whose network is used.  True: the one beside the request.</summary>
    private bool Settle(Callback? beside)
    {
        Callback? over;
        var own = false;
        lock (_lock)
        {
            own = beside is not null && _beside == beside && beside.Result.Task.IsCompleted;
            over = own ? _callback : _beside;
            if (own) _callback = beside;
            _beside = null;
        }
        Unregister(over);
        return own;
    }

    private NetworkJoin NotJoined(string message)
    {
        var active = _manager.ActiveNetwork is { } network ? _manager.GetNetworkCapabilities(network) : null;
        return new NetworkJoin(false, message, NoWay: active is null || active.HasTransport(TransportType.Cellular));
    }

    /// <summary>Lets go of the network used so far; its loss is told here when the system has not reported it yet.</summary>
    private void LookAgain()
    {
        bool gone;
        lock (_lock) gone = _bound is not null && _manager.GetNetworkCapabilities(_bound) is null;
        Drop();
        if (gone) Changed?.Invoke(new PcWifiEvent(DateTime.Now, PcWifiChange.LeftCarNetwork, _ssid, ""));
    }

    public void Doubt()
    {
        lock (_lock)
        {
            if (_callback is not { Asked: false }) return;
        }
        LookAgain();
    }

    public void Release()
    {
        Drop();
        _usersOwn = false;
    }

    private void Drop()
    {
        Callback? callback, beside;
        lock (_lock)
        {
            (callback, beside) = (_callback, _beside);
            _callback = _beside = null;
            _bound = null;
        }
        _manager.BindProcessToNetwork(null);
        Unregister(callback);
        Unregister(beside);
    }

    private void Unregister(Callback? callback)
    {
        try
        {
            if (callback is not null) _manager.UnregisterNetworkCallback(callback);
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            // Never registered: the system had refused it.
        }
    }

    private void Bind(Network network)
    {
        _bound = network;
        if (!_manager.BindProcessToNetwork(network)) Android.Util.Log.Warn("RumiCar", $"cannot use network {network}");
    }

    /// <param name="car">The car's address, when any Wi-Fi is watched: only the one with a route to it is taken.  Null for the network asked for by name.</param>
    private sealed class Callback(CarNetwork owner, Java.Net.InetAddress? car) : ConnectivityManager.NetworkCallback
    {
        /// <summary>The answer to a request: joined, or not.</summary>
        public TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>For a network that the application asked for (not one that was there).</summary>
        public bool Asked => car is null;
        private bool _lost;

        public override void OnAvailable(Network network)
        {
            if (car is null) Take(network);
        }

        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
        {
            if (car is null) return;
            foreach (var route in linkProperties.Routes)
            {
                if (route.IsDefaultRoute || !route.Matches(car)) continue;
                Take(network);
                return;
            }
        }

        private void Take(Network network)
        {
            lock (owner._lock)
            {
                // After a loss the next JoinAsync looks for the network again, with a callback of its own.
                if ((owner._callback != this && owner._beside != this) || _lost) return;
                if (owner._bound is null) owner.Bind(network);
                else if (!owner._bound.Equals(network)) return;   // the other one of the two was first
            }
            Result.TrySetResult(true);
        }

        public override void OnUnavailable() => Result.TrySetResult(false);

        public override void OnLost(Network network)
        {
            lock (owner._lock)
            {
                if ((owner._callback != this && owner._beside != this) || owner._bound is null || !owner._bound.Equals(network)) return;
                owner._bound = null;
                _lost = true;
            }
            owner._manager.BindProcessToNetwork(null);
            owner.Changed?.Invoke(new PcWifiEvent(DateTime.Now, PcWifiChange.LeftCarNetwork, owner._ssid, ""));
        }
    }
}
