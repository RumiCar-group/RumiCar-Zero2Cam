using Foundation;
using NetworkExtension;
using RumiCar.Mobile.Core;
using RumiCar.Protocol.Link;

namespace RumiCar.Mobile;

/// <summary>
/// iPhone: the car's access point is joined with NEHotspotConfiguration (the
/// system asks the user).  That needs the Hotspot Configuration entitlement of
/// a paid developer account; without it, or when the user prefers, the car's
/// Wi-Fi is chosen in the Settings application and only the connection is made
/// here.  The system does not tell an application when the Wi-Fi changes.
/// </summary>
internal sealed class CarNetwork : ICarNetwork
{
    public const string ConnectHint = "。初回は「ローカルネットワーク上のデバイスの検索」の許可が必要です（設定 → プライバシーとセキュリティ → ローカルネットワーク で確認できます）";

    private static readonly TimeSpan AssociationTimeout = TimeSpan.FromSeconds(8);

    // Kept on the phone: a network configured by an application that was then closed by force would stay configured,
    // and the phone would go on joining the car's network, which has no internet.
    private const string ConfiguredKey = "ConfiguredSsid";
    private static string? Configured
    {
        get => Preferences.Default.Get<string?>(ConfiguredKey, null);
        set
        {
            if (value is null) Preferences.Default.Remove(ConfiguredKey);
            else Preferences.Default.Set(ConfiguredKey, value);
        }
    }

    public CarNetwork() => Release();   // left over from the run before

    public bool Watched => false;
    public event Action<PcWifiEvent>? Changed { add { } remove { } }

    public async Task<NetworkJoin> JoinAsync(string ssid, string host, bool mayAsk, CancellationToken ct)
    {
        if (ssid.Length == 0) return new NetworkJoin(false, "車の Wi-Fi の名前（SSID）が設定されていません");
        if (await CurrentSsidAsync() == ssid)
        {
            return new NetworkJoin(true, "");
        }
        if (!mayAsk) return new NetworkJoin(false, "");
        try
        {
            // Not "join once": that would leave the car's network as soon as the application is in the background.
            using var configuration = new NEHotspotConfiguration(ssid) { JoinOnce = false };
            Configured = ssid;
            await NEHotspotConfigurationManager.SharedManager.ApplyConfigurationAsync(configuration);
        }
        catch (NSErrorException e) when (e.Error.Code == (nint)(long)NEHotspotConfigurationError.AlreadyAssociated)
        {
            return new NetworkJoin(true, "");
        }
        catch (NSErrorException e) when (e.Error.Code == (nint)(long)NEHotspotConfigurationError.UserDenied)
        {
            Configured = null;
            return new NetworkJoin(false, $"車の Wi-Fi（{ssid}）への接続は許可されませんでした");
        }
        catch (NSErrorException e)
        {
            return new NetworkJoin(false, $"アプリからは車の Wi-Fi に接続できません（{e.Error.LocalizedDescription}）。設定アプリの Wi-Fi で {ssid} を選んでください");
        }
        // The configuration is accepted before the phone is on the network, and also when the network is not there.
        for (var waited = TimeSpan.Zero; waited < AssociationTimeout; waited += TimeSpan.FromMilliseconds(500))
        {
            if (await CurrentSsidAsync() == ssid) return new NetworkJoin(true, $"スマホを車の Wi-Fi（{ssid}）に接続しました");
            await Task.Delay(500, ct);
        }
        return new NetworkJoin(false, $"スマホが車の Wi-Fi（{ssid}）に接続したことを確認できません");
    }

    public void Doubt() { }   // every JoinAsync asks the system anew

    /// <summary>The phone returns to its usual Wi-Fi when the car's was joined from here.</summary>
    public void Release()
    {
        if (Configured is not { } ssid) return;
        NEHotspotConfigurationManager.SharedManager.RemoveConfiguration(ssid);
        Configured = null;
    }

    /// <summary>The network's name, told (with the Access Wi-Fi Information entitlement) only for a network that this application has configured.</summary>
    private static async Task<string?> CurrentSsidAsync() => (await NEHotspotNetwork.FetchCurrentAsync())?.Ssid;
}
