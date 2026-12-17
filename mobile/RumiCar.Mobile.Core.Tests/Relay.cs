using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace RumiCar.Mobile.Core.Tests;

/// <summary>
/// The radio between the phone and the car: 127.0.0.2 relayed to the car on
/// 127.0.0.1.  It can be interrupted (nothing passes, nothing is lost, as with
/// TCP over a Wi-Fi out of reach) and it can be slow on the way to the phone.
/// </summary>
internal sealed class Relay
{
    public const string Host = "127.0.0.2";
    public volatile bool Interrupted;
    public volatile int DelayToPhoneMs;

    public Relay()
    {
        foreach (var port in new[] { 5600, 5601 })
        {
            var listener = new TcpListener(IPAddress.Parse(Host), port);
            listener.Start();
            _ = Task.Run(() => AcceptAsync(listener, port));
        }
    }

    private async Task AcceptAsync(TcpListener listener, int port)
    {
        while (true)
        {
            var phone = await listener.AcceptSocketAsync();
            _ = Task.Run(async () =>
            {
                try
                {
                    phone.NoDelay = true;
                    while (Interrupted) await Task.Delay(5);
                    var car = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await car.ConnectAsync("127.0.0.1", port);
                    _ = PumpAsync(phone, car, () => 0);
                    _ = PumpAsync(car, phone, () => DelayToPhoneMs);
                }
                catch (SocketException)
                {
                    phone.Dispose();
                }
            });
        }
    }

    private async Task PumpAsync(Socket from, Socket to, Func<int> delay)
    {
        var queue = Channel.CreateUnbounded<(long Due, byte[] Data)>();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var (due, data) in queue.Reader.ReadAllAsync())
                {
                    while (Interrupted || Environment.TickCount64 < due) await Task.Delay(1);
                    if (data.Length == 0) to.Shutdown(SocketShutdown.Send);
                    else await to.SendAsync(data);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                from.Dispose();
                to.Dispose();
            }
        });
        var buffer = new byte[65536];
        try
        {
            while (await from.ReceiveAsync(buffer) is var n and > 0) queue.Writer.TryWrite((Environment.TickCount64 + delay(), buffer[..n]));
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        queue.Writer.TryWrite((0, []));
        queue.Writer.Complete();
    }
}
