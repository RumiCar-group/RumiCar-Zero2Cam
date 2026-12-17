using RumiCar.Protocol.Link;

namespace RumiCar.Mobile.Core;

/// <summary>What became of putting the phone on the car's Wi-Fi.</summary>
/// <param name="Ready">The phone is on the car's network, as far as the system tells.</param>
/// <param name="Message">One line for the log ("" = nothing to say).</param>
/// <param name="NoWay">There is no network that could lead to the car (only the mobile one): connecting is not tried.</param>
public sealed record NetworkJoin(bool Ready, string Message, bool NoWay = false);

/// <summary>
/// The phone's Wi-Fi as the drive manager needs it (Android: ConnectivityManager,
/// iPhone: NEHotspotConfiguration).  The car's access point has no internet, so
/// the phone does not use it by itself: the application asks for it.
/// </summary>
public interface ICarNetwork
{
    /// <summary>Loss and return of the car's network are reported (<see cref="Changed"/>); otherwise their absence says nothing.</summary>
    bool Watched { get; }

    /// <summary>The phone's Wi-Fi left the car's network or came back to it.  Raised on any thread.</summary>
    event Action<PcWifiEvent>? Changed;

    /// <summary>
    /// Puts the phone on the car's network and sends the application's connections
    /// through it.  Returns at once when it already is.  May show the system's own
    /// dialog.  Never throws except for the cancellation.
    /// </summary>
    /// <param name="mayAsk">False: use the car's network only if the phone is already on it.</param>
    Task<NetworkJoin> JoinAsync(string ssid, string host, bool mayAsk, CancellationToken ct);

    /// <summary>
    /// The system says that the car cannot be reached over the network found by the
    /// last <see cref="JoinAsync"/>: the next one looks again.  A network that the
    /// application asked for itself is kept.
    /// </summary>
    void Doubt();

    /// <summary>The car is no longer used: the phone goes back to its usual network.</summary>
    void Release();
}
