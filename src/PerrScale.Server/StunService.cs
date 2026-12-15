using System.Net;
using System.Net.Sockets;
using PerrScale.Core.Transport;

namespace PerrScale.Server;

/// <summary>Répond aux clients qui demandent leur adresse publique (RFC 5389, requête Binding uniquement).</summary>
public sealed class StunService(ServerOptions options, ILogger<StunService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (options.StunPort <= 0) return;
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        try { socket.Bind(new IPEndPoint(IPAddress.IPv6Any, options.StunPort)); }
        catch (SocketException e)
        {
            log.LogError("Port UDP {Port} indisponible ({Error}) : connexions directes entre réseaux différents dégradées", options.StunPort, e.SocketErrorCode);
            return;
        }
        log.LogInformation("STUN à l'écoute sur UDP {Port}", options.StunPort);

        var buffer = new byte[1500];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), ct);
                if (Stun.IsRequest(buffer.AsSpan(0, r.ReceivedBytes)))
                    await socket.SendToAsync(Stun.CreateResponse(buffer.AsSpan(0, r.ReceivedBytes), (IPEndPoint)r.RemoteEndPoint), SocketFlags.None, r.RemoteEndPoint, ct);
            }
            catch (SocketException) { /* ICMP d'un client parti */ }
            catch (OperationCanceledException) { return; }
        }
    }
}
