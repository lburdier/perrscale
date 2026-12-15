using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PerrScale.Core.Identity;

/// <summary>
/// Identifiant public d'un ordinateur : 12 chiffres dérivés de sa clé publique.
/// Il n'est donc pas attribué par le serveur : chacun peut vérifier qu'une clé correspond à un identifiant.
/// </summary>
public static class DeviceId
{
    private const ulong Floor = 100_000_000_000;
    private const ulong Span = 900_000_000_000;

    public static string FromPublicKey(ReadOnlySpan<byte> spki)
    {
        var prefix = Encoding.ASCII.GetBytes("PerrScale-ID-v1");
        var buffer = new byte[prefix.Length + spki.Length];
        prefix.CopyTo(buffer, 0);
        spki.CopyTo(buffer.AsSpan(prefix.Length));
        var value = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(buffer));
        return (Floor + value % Span).ToString();
    }

    /// <summary>Empreinte lisible d'une clé publique, à comparer à voix haute ou visuellement.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> spki)
    {
        var hex = Convert.ToHexString(SHA256.HashData(spki));
        return string.Join(' ', Enumerable.Range(0, 8).Select(i => hex.Substring(i * 4, 4)));
    }

    public static string Format(string? id) =>
        id is { Length: 12 } ? $"{id[..3]} {id[3..6]} {id[6..9]} {id[9..]}" : id ?? "";

    /// <summary>Nettoie une saisie utilisateur ; renvoie null si ce n'est pas un identifiant plausible.</summary>
    public static string? Parse(string? input)
    {
        if (input is null) return null;
        var digits = new string(input.Where(char.IsAsciiDigit).ToArray());
        var others = input.Any(c => !char.IsAsciiDigit(c) && !char.IsWhiteSpace(c) && c is not ('-' or '.' or ' ' or ' '));
        return !others && digits.Length == 12 && digits[0] != '0' ? digits : null;
    }
}
