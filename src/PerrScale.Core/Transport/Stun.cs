using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PerrScale.Core.Transport;

/// <summary>Sous-ensemble de STUN (RFC 5389) : demander « quelle est mon adresse publique ? » et y répondre.</summary>
public static class Stun
{
    private const uint Cookie = 0x2112A442;

    public static byte[] CreateRequest(out byte[] transactionId)
    {
        transactionId = RandomNumberGenerator.GetBytes(12);
        var p = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(p, 0x0001);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), Cookie);
        transactionId.CopyTo(p, 8);
        return p;
    }

    public static bool IsRequest(ReadOnlySpan<byte> p) =>
        p.Length >= 20 && BinaryPrimitives.ReadUInt16BigEndian(p) == 0x0001 && BinaryPrimitives.ReadUInt32BigEndian(p[4..]) == Cookie;

    public static byte[] CreateResponse(ReadOnlySpan<byte> request, IPEndPoint from)
    {
        var address = (from.Address.IsIPv4MappedToIPv6 ? from.Address.MapToIPv4() : from.Address).GetAddressBytes();
        var p = new byte[20 + 4 + 4 + address.Length];
        BinaryPrimitives.WriteUInt16BigEndian(p, 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)(p.Length - 20));
        request.Slice(4, 16).CopyTo(p.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(20), 0x0020); // XOR-MAPPED-ADDRESS
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(22), (ushort)(4 + address.Length));
        p[25] = (byte)(address.Length == 4 ? 1 : 2);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(26), (ushort)(from.Port ^ (int)(Cookie >> 16)));
        for (var i = 0; i < address.Length; i++) p[28 + i] = (byte)(address[i] ^ p[4 + i]);
        return p;
    }

    public static IPEndPoint? ParseResponse(ReadOnlySpan<byte> p, ReadOnlySpan<byte> transactionId)
    {
        if (p.Length < 20 || BinaryPrimitives.ReadUInt16BigEndian(p) != 0x0101 || !p.Slice(8, 12).SequenceEqual(transactionId)) return null;
        var end = Math.Min(p.Length, 20 + BinaryPrimitives.ReadUInt16BigEndian(p[2..]));
        for (var at = 20; at + 4 <= end;)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(p[at..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(p[(at + 2)..]);
            if (at + 4 + length > end) return null;
            if (type == 0x0020 && length is 8 or 20)
            {
                var value = p.Slice(at + 4, length);
                var port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]) ^ (int)(Cookie >> 16);
                var address = value[4..].ToArray();
                for (var i = 0; i < address.Length; i++) address[i] ^= p[4 + i];
                return new IPEndPoint(new IPAddress(address), port);
            }
            at += 4 + ((length + 3) & ~3);
        }
        return null;
    }

    /// <summary>Interroge plusieurs serveurs depuis la socket qui servira ensuite à la connexion directe.</summary>
    public static async Task<IPEndPoint?> QueryAsync(Socket socket, IReadOnlyList<(string Host, int Port)> servers, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var request = CreateRequest(out var id);
        var targets = new List<IPEndPoint>();
        foreach (var (host, port) in servers)
        {
            try
            {
                var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cts.Token);
                if (addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) is { } v4) targets.Add(new IPEndPoint(v4.MapToIPv6(), port));
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { }
        }
        if (targets.Count == 0) return null;

        async Task<IPEndPoint> ReceiveAsync()
        {
            var buffer = new byte[2048];
            while (true)
            {
                try
                {
                    var r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), cts.Token);
                    if (ParseResponse(buffer.AsSpan(0, r.ReceivedBytes), id) is { } mapped) return mapped;
                }
                catch (SocketException) { await Task.Delay(5, cts.Token); }
            }
        }

        var receive = ReceiveAsync();
        try
        {
            while (!receive.IsCompleted)
            {
                foreach (var t in targets)
                {
                    try { await socket.SendToAsync(request, SocketFlags.None, t, cts.Token); }
                    catch (SocketException) { }
                }
                await Task.WhenAny(receive, Task.Delay(250, cts.Token));
                if (!receive.IsCompleted) cts.Token.ThrowIfCancellationRequested();
            }
            return await receive;
        }
        catch (OperationCanceledException)
        {
            // La socket sera réutilisée : s'assurer que plus aucune réception n'est en cours.
            try { await receive; } catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
