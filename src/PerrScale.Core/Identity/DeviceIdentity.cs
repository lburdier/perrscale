using System.Security.Cryptography;
using PerrScale.Core.Security;

namespace PerrScale.Core.Identity;

/// <summary>Paire de clés ECDSA P-256 qui identifie cet ordinateur. La clé privée ne quitte jamais la machine.</summary>
public sealed class DeviceIdentity : IDisposable
{
    private readonly ECDsa _key;
    private readonly object _gate = new();

    private DeviceIdentity(ECDsa key)
    {
        _key = key;
        PublicKey = key.ExportSubjectPublicKeyInfo();
        Id = DeviceId.FromPublicKey(PublicKey);
    }

    public byte[] PublicKey { get; }
    public string Id { get; }
    public string Fingerprint => DeviceId.Fingerprint(PublicKey);

    public static DeviceIdentity Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static DeviceIdentity LoadOrCreate(string path, ISecretProtector protector)
    {
        if (File.Exists(path))
        {
            var pkcs8 = protector.Unprotect(File.ReadAllBytes(path));
            try
            {
                var key = ECDsa.Create();
                key.ImportPkcs8PrivateKey(pkcs8, out _);
                return new DeviceIdentity(key);
            }
            finally { CryptographicOperations.ZeroMemory(pkcs8); }
        }

        var identity = Create();
        var exported = identity._key.ExportPkcs8PrivateKey();
        try { AtomicFile.WriteAllBytes(path, protector.Protect(exported)); }
        finally { CryptographicOperations.ZeroMemory(exported); }
        return identity;
    }

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        lock (_gate) return _key.SignData(data, HashAlgorithmName.SHA256);
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var read);
            if (read != publicKey.Length || key.KeySize != 256) return false;
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { return false; }
    }

    public void Dispose() => _key.Dispose();
}
