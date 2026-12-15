using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PerrScale.Core;

public static class WakeOnLan
{
    public static byte[] MagicPacket(string mac)
    {
        var digits = mac.Replace(":", "").Replace("-", "");
        if (digits.Length != 12 || !digits.All(char.IsAsciiHexDigit)) throw new FormatException("Adresse MAC invalide.");
        var address = Enumerable.Range(0, 6).Select(i => byte.Parse(digits.AsSpan(i * 2, 2), NumberStyles.HexNumber)).ToArray();
        var packet = new byte[102];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++) address.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    /// <summary>Diffuse le paquet de réveil sur chaque réseau local de cette machine (ports 7 et 9, répété trois fois).</summary>
    public static async Task SendAsync(IEnumerable<string> macs)
    {
        var packets = macs.Distinct().Take(16).Select(MagicPacket).ToArray();
        for (var round = 0; round < 3; round++)
        {
            foreach (var (local, broadcast) in LocalNetworks())
            {
                try
                {
                    using var udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                    foreach (var packet in packets)
                    foreach (var port in new[] { 9, 7 })
                    {
                        await udp.SendAsync(packet, new IPEndPoint(broadcast, port));
                        await udp.SendAsync(packet, new IPEndPoint(IPAddress.Broadcast, port));
                    }
                }
                catch (SocketException) { /* interface sans diffusion (VPN…) */ }
            }
            await Task.Delay(150);
        }
    }

    public static IEnumerable<(IPAddress Local, IPAddress Broadcast)> LocalNetworks()
    {
        foreach (var nic in Physical())
        foreach (var u in nic.GetIPProperties().UnicastAddresses)
        {
            if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.PrefixLength is 0 or 32) continue;
            byte[] ip = u.Address.GetAddressBytes(), mask = u.IPv4Mask.GetAddressBytes();
            yield return (u.Address, new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
        }
    }

    public static string[] LocalMacAddresses() => Physical()
        .Select(n => n.GetPhysicalAddress().GetAddressBytes()).Where(b => b.Length == 6 && b.Any(x => x != 0))
        .Select(b => string.Join(':', b.Select(x => x.ToString("X2")))).Distinct().Take(8).ToArray();

    private static IEnumerable<NetworkInterface> Physical() => NetworkInterface.GetAllNetworkInterfaces().Where(n =>
        n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet
        && n.OperationalStatus == OperationalStatus.Up);
}
