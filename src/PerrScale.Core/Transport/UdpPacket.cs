using System.Buffers.Binary;

namespace PerrScale.Core.Transport;

internal enum PacketType : byte { Punch = 1, PunchAck, Nominate, NominateAck, Data, Ack, Ping, Close }

/// <summary>En-tête commun aux paquets UDP : magique (1) | type (1) | identifiant de connexion (8).</summary>
internal static class UdpPacket
{
    // 0xC5 : les deux bits de poids fort à 1 distinguent nos paquets des réponses STUN (qui commencent par 00).
    public const byte Magic = 0xC5;
    public const int HeaderSize = 10;
    public const int MaxSize = 1200;

    public static void WriteHeader(Span<byte> p, PacketType type, ulong connectionId)
    {
        p[0] = Magic;
        p[1] = (byte)type;
        BinaryPrimitives.WriteUInt64LittleEndian(p[2..], connectionId);
    }

    public static byte[] Simple(PacketType type, ulong connectionId)
    {
        var p = new byte[HeaderSize];
        WriteHeader(p, type, connectionId);
        return p;
    }

    public static bool TryParse(ReadOnlySpan<byte> p, ulong connectionId, out PacketType type)
    {
        type = 0;
        if (p.Length < HeaderSize || p[0] != Magic || BinaryPrimitives.ReadUInt64LittleEndian(p[2..]) != connectionId) return false;
        type = (PacketType)p[1];
        return true;
    }
}
