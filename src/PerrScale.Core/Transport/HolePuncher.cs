using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PerrScale.Core.Transport;

/// <summary>
/// Établit un chemin UDP direct entre deux machines derrière des box/NAT différentes : chacune envoie des paquets
/// vers toutes les adresses possibles de l'autre, ce qui ouvre son propre NAT au trafic retour.
/// </summary>
public static class HolePuncher
{
    public static Socket CreateSocket()
    {
        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        if (OperatingSystem.IsWindows())
        {
            const int SioUdpConnReset = unchecked((int)0x9800000C);
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); // ignore les ICMP « port injoignable »
        }
        socket.ReceiveBufferSize = 4 * 1024 * 1024;
        socket.SendBufferSize = 1024 * 1024;
        socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        return socket;
    }

    /// <summary>Adresses locales (même réseau) puis adresse publique (réseaux différents).</summary>
    public static async Task<List<string>> GatherCandidatesAsync(Socket socket, IReadOnlyList<(string, int)> stunServers, CancellationToken ct)
    {
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        var local = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var a = unicast.Address;
                if (a.IsIPv6LinkLocal || a.IsIPv6Teredo || a.Equals(IPAddress.IPv6Loopback)) continue;
                if (a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) local.Add(a);
            }
        }
        // L'adresse publique passe en premier : elle ne doit jamais être évincée par la limite de candidats.
        var result = new List<string>();
        if (await Stun.QueryAsync(socket, stunServers, TimeSpan.FromSeconds(1.5), ct) is { } mapped) result.Add(mapped.ToString());
        result.AddRange(local.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).Select(a => new IPEndPoint(a, port).ToString()));
        return result.Distinct().Take(16).ToList();
    }

    /// <param name="controlling">Le contrôleur choisit le chemin (« nomination ») ; l'hôte s'y conforme.</param>
    /// <returns>L'adresse du pair, ou null si aucun chemin direct n'a été trouvé à temps.</returns>
    public static async Task<IPEndPoint?> PunchAsync(Socket socket, ulong connectionId, IEnumerable<string> remoteCandidates, bool controlling, TimeSpan timeout, CancellationToken ct)
    {
        var targets = new HashSet<IPEndPoint>();
        foreach (var c in remoteCandidates.Take(16))
            if (IPEndPoint.TryParse(c, out var ep) && ep.Port > 0) targets.Add(new IPEndPoint(ep.Address.MapToIPv6(), ep.Port));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        IPEndPoint? nominated = null;

        async Task SendAsync(PacketType type, EndPoint to)
        {
            try { await socket.SendToAsync(UdpPacket.Simple(type, connectionId), SocketFlags.None, to, cts.Token); }
            catch (SocketException) { /* adresse injoignable depuis cette interface */ }
        }

        async Task SendLoopAsync()
        {
            while (true)
            {
                IPEndPoint[] snapshot;
                IPEndPoint? chosen;
                lock (targets) { snapshot = [.. targets]; chosen = nominated; }
                if (chosen is not null) await SendAsync(PacketType.Nominate, chosen);
                else foreach (var t in snapshot) await SendAsync(PacketType.Punch, t);
                await Task.Delay(chosen is null ? 100 : 50, cts.Token);
            }
        }

        var sender = SendLoopAsync();
        try
        {
            var buffer = new byte[2048];
            while (true)
            {
                SocketReceiveFromResult r;
                try { r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), cts.Token); }
                catch (SocketException) { await Task.Delay(5, cts.Token); continue; }
                if (!UdpPacket.TryParse(buffer.AsSpan(0, r.ReceivedBytes), connectionId, out var type)) continue;
                var from = (IPEndPoint)r.RemoteEndPoint;
                switch (type)
                {
                    case PacketType.Punch:
                        // Adresse inattendue = NAT symétrique en face : on l'ajoute aux cibles.
                        lock (targets) if (targets.Count < 32) targets.Add(from);
                        await SendAsync(PacketType.PunchAck, from);
                        break;
                    case PacketType.PunchAck when controlling:
                        bool first;
                        lock (targets) { first = nominated is null; nominated ??= from; }
                        if (first) await SendAsync(PacketType.Nominate, from);
                        break;
                    case PacketType.Nominate when !controlling:
                        await SendAsync(PacketType.NominateAck, from);
                        return from;
                    case PacketType.NominateAck when controlling:
                        return from;
                }
            }
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            cts.Cancel();
            try { await sender; } catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        }
    }
}
