using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PerrScale.Core.Security;

/// <summary>Codes à usage unique basés sur le temps (RFC 6238, SHA-1, 6 chiffres, 30 s) : compatibles avec toutes les applications d'authentification.</summary>
public static class Totp
{
    private const int StepSeconds = 30;
    private const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static string Compute(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, hash);
        var offset = hash[19] & 0x0F;
        var code = (BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF) % 1_000_000;
        return code.ToString("D6");
    }

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>
    /// Vérifie un code avec une tolérance d'un pas. <paramref name="lastUsedStep"/> empêche de rejouer un code déjà utilisé.
    /// Renvoie le pas accepté, ou null.
    /// </summary>
    public static long? Verify(ReadOnlySpan<byte> secret, string? code, DateTimeOffset now, long lastUsedStep)
    {
        if (code is null) return null;
        var cleaned = new string(code.Where(char.IsAsciiDigit).ToArray());
        if (cleaned.Length != 6) return null;
        var current = StepAt(now);
        long? accepted = null;
        for (var step = current - 1; step <= current + 1; step++)
        {
            var equal = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Compute(secret, step)), Encoding.ASCII.GetBytes(cleaned));
            if (equal && step > lastUsedStep) accepted = step;
        }
        return accepted;
    }

    public static string ToBase32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Base32[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) sb.Append(Base32[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static string ProvisioningUri(ReadOnlySpan<byte> secret, string account) =>
        $"otpauth://totp/PerrScale:{Uri.EscapeDataString(account)}?secret={ToBase32(secret)}&issuer=PerrScale&algorithm=SHA1&digits=6&period={StepSeconds}";
}
