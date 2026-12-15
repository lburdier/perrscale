using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PerrScale.Core.Identity;
using PerrScale.Core.Transport;

namespace PerrScale.Core.Security;

/// <summary>
/// Chiffrement de bout en bout. Échange ECDH P-256 éphémère (confidentialité persistante), authentifié par les clés
/// d'identité ECDSA des deux machines, puis AES-256-GCM. Le relais et le serveur ne voient que des octets chiffrés.
/// </summary>
public sealed class SecureChannel : IAsyncDisposable
{
    private const byte Version = 1;
    private const int TagSize = 16;
    private static readonly byte[] Prologue = Encoding.ASCII.GetBytes("PerrScale-E2E-v1");

    private readonly ITransport _transport;
    private readonly AesGcm _sendKey, _receiveKey;
    private ulong _sendCounter, _receiveCounter;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private SecureChannel(ITransport transport, byte[] sendKey, byte[] receiveKey, byte[] binding, byte[] peerKey)
    {
        _transport = transport;
        _sendKey = new AesGcm(sendKey, TagSize);
        _receiveKey = new AesGcm(receiveKey, TagSize);
        ChannelBinding = binding;
        PeerPublicKey = peerKey;
        PeerId = DeviceId.FromPublicKey(peerKey);
    }

    /// <summary>Valeur unique à ce canal ; les preuves de mot de passe y sont liées.</summary>
    public byte[] ChannelBinding { get; }
    public byte[] PeerPublicKey { get; }
    public string PeerId { get; }
    public ITransport Transport => _transport;

    /// <param name="expectedHostId">Identifiant visé : la clé présentée par l'hôte doit y correspondre.</param>
    /// <param name="pinnedKey">Clé mémorisée lors d'une connexion précédente, le cas échéant.</param>
    public static async Task<SecureChannel> ConnectAsync(ITransport transport, DeviceIdentity identity, string expectedHostId, byte[]? pinnedKey, CancellationToken ct)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var spki = ephemeral.ExportSubjectPublicKeyInfo();
        byte[] hello = [Version, .. RandomNumberGenerator.GetBytes(32), .. spki];
        await transport.SendAsync(hello, ct);

        var reply = await transport.ReceiveAsync(ct) ?? throw new IOException("L'hôte a fermé la connexion.");
        var plainLength = 33 + spki.Length;
        if (reply.Length < plainLength + 2 || reply[0] != Version) throw new CryptographicException("Version de protocole incompatible.");
        var secret = Agree(ephemeral, reply.AsSpan(33, spki.Length));
        var sealedIdentity = reply[plainLength..];
        var th1 = Hash(Prologue, hello, reply[..plainLength]);
        var hostKey = OpenIdentity(secret, th1, "hs h2c", "host", sealedIdentity);
        if (DeviceId.FromPublicKey(hostKey) != expectedHostId) throw new CryptographicException("L'ordinateur joint n'est pas celui demandé (clé d'identité différente).");
        if (pinnedKey is not null && !CryptographicOperations.FixedTimeEquals(pinnedKey, hostKey)) throw new CryptographicException("La clé d'identité de cet ordinateur a changé depuis la dernière connexion.");

        var th2 = Hash(th1, sealedIdentity);
        var finish = SealIdentity(secret, th2, "hs c2h", "client", identity);
        await transport.SendAsync(finish, ct);
        var th3 = Hash(th2, finish);
        return new SecureChannel(transport, Derive(secret, th3, "app c2h"), Derive(secret, th3, "app h2c"), Derive(secret, th3, "binding"), hostKey);
    }

    public static async Task<SecureChannel> AcceptAsync(ITransport transport, DeviceIdentity identity, CancellationToken ct)
    {
        var hello = await transport.ReceiveAsync(ct) ?? throw new IOException("Le client a fermé la connexion.");
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var spki = ephemeral.ExportSubjectPublicKeyInfo();
        if (hello.Length != 33 + spki.Length || hello[0] != Version) throw new CryptographicException("Version de protocole incompatible.");
        var secret = Agree(ephemeral, hello.AsSpan(33));
        byte[] plain = [Version, .. RandomNumberGenerator.GetBytes(32), .. spki];
        var th1 = Hash(Prologue, hello, plain);
        var sealedIdentity = SealIdentity(secret, th1, "hs h2c", "host", identity);
        byte[] reply = [.. plain, .. sealedIdentity];
        await transport.SendAsync(reply, ct);

        var th2 = Hash(th1, sealedIdentity);
        var finish = await transport.ReceiveAsync(ct) ?? throw new IOException("Le client a fermé la connexion.");
        var clientKey = OpenIdentity(secret, th2, "hs c2h", "client", finish);
        var th3 = Hash(th2, finish);
        return new SecureChannel(transport, Derive(secret, th3, "app h2c"), Derive(secret, th3, "app c2h"), Derive(secret, th3, "binding"), clientKey);
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        // L'ordre des compteurs doit suivre l'ordre d'envoi : un seul émetteur à la fois.
        await _sendLock.WaitAsync(ct);
        try
        {
            var packet = new byte[message.Length + TagSize];
            _sendKey.Encrypt(Nonce(_sendCounter++), message.Span, packet.AsSpan(0, message.Length), packet.AsSpan(message.Length));
            await _transport.SendAsync(packet, ct);
        }
        finally { _sendLock.Release(); }
    }

    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        var packet = await _transport.ReceiveAsync(ct);
        if (packet is null) return null;
        if (packet.Length < TagSize) throw new CryptographicException("Message chiffré tronqué.");
        var message = new byte[packet.Length - TagSize];
        _receiveKey.Decrypt(Nonce(_receiveCounter++), packet.AsSpan(0, message.Length), packet.AsSpan(message.Length), message);
        return message;
    }

    public async ValueTask DisposeAsync() => await _transport.DisposeAsync();

    private static byte[] Nonce(ulong counter)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        return nonce;
    }

    private static byte[] Agree(ECDiffieHellman own, ReadOnlySpan<byte> peerSpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
        if (peer.KeySize != 256) throw new CryptographicException("Courbe inattendue.");
        using var key = peer.PublicKey;
        return own.DeriveRawSecretAgreement(key);
    }

    private static byte[] Derive(byte[] secret, byte[] transcript, string label) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, Encoding.ASCII.GetBytes(label));

    private static byte[] Hash(params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(length, part.Length); // longueurs explicites : aucune ambiguïté de découpage
            h.AppendData(length);
            h.AppendData(part);
        }
        return h.GetHashAndReset();
    }

    private static byte[] SignedData(string role, byte[] transcript, byte[] publicKey) =>
        [.. Encoding.ASCII.GetBytes("PerrScale identity " + role + "\0"), .. transcript, .. publicKey];

    private static byte[] SealIdentity(byte[] secret, byte[] transcript, string label, string role, DeviceIdentity identity)
    {
        var signature = identity.Sign(SignedData(role, transcript, identity.PublicKey));
        byte[] clear = [(byte)identity.PublicKey.Length, .. identity.PublicKey, .. signature];
        var packet = new byte[clear.Length + TagSize];
        using var aes = new AesGcm(Derive(secret, transcript, label), TagSize);
        aes.Encrypt(new byte[12], clear, packet.AsSpan(0, clear.Length), packet.AsSpan(clear.Length));
        return packet;
    }

    private static byte[] OpenIdentity(byte[] secret, byte[] transcript, string label, string role, byte[] packet)
    {
        if (packet.Length < TagSize + 2) throw new CryptographicException("Négociation tronquée.");
        var clear = new byte[packet.Length - TagSize];
        using var aes = new AesGcm(Derive(secret, transcript, label), TagSize);
        aes.Decrypt(new byte[12], packet.AsSpan(0, clear.Length), packet.AsSpan(clear.Length), clear);
        int keyLength = clear[0];
        if (clear.Length < 1 + keyLength + 8) throw new CryptographicException("Identité tronquée.");
        var key = clear.AsSpan(1, keyLength).ToArray();
        if (!DeviceIdentity.Verify(key, SignedData(role, transcript, key), clear.AsSpan(1 + keyLength))) throw new CryptographicException("Signature d'identité invalide.");
        return key;
    }
}
