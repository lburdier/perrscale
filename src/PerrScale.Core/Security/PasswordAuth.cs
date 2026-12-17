using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using BigInteger = Org.BouncyCastle.Math.BigInteger;

namespace PerrScale.Core.Security;

/// <summary>Ce que l'hôte conserve d'un mot de passe : un vérificateur SRP, inutilisable pour se connecter ailleurs.</summary>
public sealed record PasswordVerifier(byte[] Salt, int Iterations, byte[] Verifier)
{
    public const int DefaultIterations = 210_000;

    public static PasswordVerifier Create(string password, int iterations = DefaultIterations) => Create(password, RandomNumberGenerator.GetBytes(16), iterations);

    /// <summary>Vérifie un mot de passe saisi sur cet ordinateur. À distance, seul l'échange SRP sert : le mot de passe ne circule pas.</summary>
    public bool Matches(string password) => CryptographicOperations.FixedTimeEquals(Create(password, Salt, Iterations).Verifier, Verifier);

    private static PasswordVerifier Create(string password, byte[] salt, int iterations)
    {
        var generator = new Srp6VerifierGenerator();
        generator.Init(Srp.Group, new Sha256Digest());
        var v = generator.GenerateVerifier(salt, Srp.Identity, Srp.Stretch(password, salt, iterations));
        return new PasswordVerifier(salt, iterations, v.ToByteArrayUnsigned());
    }
}

internal static class Srp
{
    public static readonly Srp6GroupParameters Group = Srp6StandardGroups.rfc5054_2048;
    public static readonly byte[] Identity = Encoding.ASCII.GetBytes("PerrScale");
    public const int MaxIterations = 2_000_000;

    public static byte[] Stretch(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, 32);

    public static byte[] SessionKey(BigInteger secret, byte[] channelBinding) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret.ToByteArrayUnsigned(), 32, channelBinding, Encoding.ASCII.GetBytes("PerrScale srp v1"));

    public static byte[] Proof(byte[] key, string role, byte[] a, byte[] b)
    {
        byte[] data = [.. Encoding.ASCII.GetBytes(role), .. SHA256.HashData(a), .. SHA256.HashData(b)];
        return HMACSHA256.HashData(key, data);
    }
}

/// <summary>
/// Côté hôte d'un échange SRP-6a. Le mot de passe n'est jamais transmis, et la preuve est liée au canal chiffré :
/// un serveur intermédiaire malveillant ne peut ni le deviner hors ligne, ni relayer la preuve.
/// </summary>
public sealed class PasswordHostExchange
{
    private readonly Srp6Server _server = new();
    private readonly byte[] _channelBinding;

    public PasswordHostExchange(PasswordVerifier verifier, byte[] channelBinding)
    {
        _channelBinding = channelBinding;
        _server.Init(Srp.Group, new BigInteger(1, verifier.Verifier), new Sha256Digest(), new SecureRandom());
        Salt = verifier.Salt;
        Iterations = verifier.Iterations;
        B = _server.GenerateServerCredentials().ToByteArrayUnsigned();
    }

    public byte[] Salt { get; }
    public int Iterations { get; }
    public byte[] B { get; }

    /// <summary>Renvoie la preuve de l'hôte si celle du client est correcte, sinon null.</summary>
    public byte[]? Verify(byte[] a, byte[] clientProof)
    {
        try
        {
            var key = Srp.SessionKey(_server.CalculateSecret(new BigInteger(1, a)), _channelBinding);
            return CryptographicOperations.FixedTimeEquals(Srp.Proof(key, "client", a, B), clientProof)
                ? Srp.Proof(key, "host", a, B)
                : null;
        }
        catch (CryptoException) { return null; }
    }
}

public sealed class PasswordClientExchange
{
    private readonly byte[] _key;
    private readonly byte[] _b;

    public PasswordClientExchange(string password, byte[] salt, int iterations, byte[] b, byte[] channelBinding)
    {
        if (salt.Length < 8 || iterations is < 1 or > Srp.MaxIterations) throw new CryptographicException("Paramètres d'authentification invalides.");
        var client = new Srp6Client();
        client.Init(Srp.Group, new Sha256Digest(), new SecureRandom());
        A = client.GenerateClientCredentials(salt, Srp.Identity, Srp.Stretch(password, salt, iterations)).ToByteArrayUnsigned();
        try { _key = Srp.SessionKey(client.CalculateSecret(new BigInteger(1, b)), channelBinding); }
        catch (CryptoException e) { throw new CryptographicException("Échange de mot de passe invalide.", e); }
        _b = b;
        Proof = Srp.Proof(_key, "client", A, b);
    }

    public byte[] A { get; }
    public byte[] Proof { get; }

    public bool VerifyHost(byte[]? hostProof) =>
        hostProof is not null && CryptographicOperations.FixedTimeEquals(Srp.Proof(_key, "host", A, _b), hostProof);
}

public static class AccessCode
{
    // Sans caractères ambigus (0/O, 1/I/L).
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    /// <summary>Code de session temporaire affiché à l'écran de l'hôte (≈ 40 bits, protégé par la limitation de tentatives).</summary>
    public static string New() => RandomNumberGenerator.GetString(Alphabet, 4) + "-" + RandomNumberGenerator.GetString(Alphabet, 4);

    /// <summary>
    /// Première moitié, connue du serveur : elle lui sert à retrouver l'ordinateur. La seconde n'est jamais transmise ;
    /// le code entier n'est prouvé qu'à l'hôte, par SRP.
    /// </summary>
    public static string LookupKey(string code) => code[..4];

    /// <summary>Code saisi par l'utilisateur, remis en forme ; null si ce n'en est pas un.</summary>
    public static string? Parse(string? input)
    {
        if (input is null || input.Any(c => !char.IsAsciiLetterOrDigit(c) && !char.IsWhiteSpace(c) && c != '-')) return null;
        var code = Normalize(input);
        return code.Length == 9 && code.All(c => c == '-' || Alphabet.Contains(c)) ? code : null;
    }

    /// <summary>« abcd efgh », « ABCDEFGH » et « ABCD-EFGH » désignent le même code.</summary>
    public static string Normalize(string input)
    {
        var compact = new string(input.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return compact.Length == 8 ? compact[..4] + "-" + compact[4..] : input;
    }
}
