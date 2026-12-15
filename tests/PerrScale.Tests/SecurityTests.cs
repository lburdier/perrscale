using System.Security.Cryptography;
using System.Text;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Transport;

namespace PerrScale.Tests;

public class SecurityTests
{
    [Fact]
    public void Identifiant_derive_de_la_cle_et_se_relit()
    {
        using var a = DeviceIdentity.Create();
        Assert.Equal(12, a.Id.Length);
        Assert.Equal(a.Id, DeviceId.Parse(DeviceId.Format(a.Id)));
        Assert.Equal(a.Id, DeviceId.FromPublicKey(a.PublicKey));
        Assert.Null(DeviceId.Parse("12 345"));
        Assert.Null(DeviceId.Parse("abc" + a.Id));
    }

    [Fact]
    public void Identite_persistante_et_chiffree_par_dpapi()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        try
        {
            string id;
            using (var created = DeviceIdentity.LoadOrCreate(path, new DpapiProtector(false))) id = created.Id;
            using var loaded = DeviceIdentity.LoadOrCreate(path, new DpapiProtector(false));
            Assert.Equal(id, loaded.Id);
            using var key = ECDsa.Create();
            Assert.ThrowsAny<CryptographicException>(() => key.ImportPkcs8PrivateKey(File.ReadAllBytes(path), out _));
        }
        finally { File.Delete(path); }
    }

    // Vecteurs de la RFC 6238 (SHA-1), tronqués à 6 chiffres.
    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(20000000000, "353130")]
    public void Totp_conforme_rfc6238(long time, string expected) =>
        Assert.Equal(expected, Totp.Compute(Encoding.ASCII.GetBytes("12345678901234567890"), Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(time))));

    [Fact]
    public void Totp_refuse_le_rejeu_et_les_codes_perimes()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.UtcNow;
        var code = Totp.Compute(secret, Totp.StepAt(now));
        var step = Totp.Verify(secret, code, now, 0);
        Assert.NotNull(step);
        Assert.Null(Totp.Verify(secret, code, now, step.Value));
        Assert.Null(Totp.Verify(secret, code, now.AddMinutes(5), 0));
    }

    [Fact]
    public void Base32_conforme_rfc4648() => Assert.Equal("MZXW6YTBOI", Totp.ToBase32(Encoding.ASCII.GetBytes("foobar")));

    [Fact]
    public void Mot_de_passe_correct_authentifie_les_deux_cotes()
    {
        var binding = RandomNumberGenerator.GetBytes(32);
        var host = new PasswordHostExchange(PasswordVerifier.Create("Été à Bordeaux !", 1000), binding);
        var client = new PasswordClientExchange("Été à Bordeaux !", host.Salt, host.Iterations, host.B, binding);
        var proof = host.Verify(client.A, client.Proof);
        Assert.NotNull(proof);
        Assert.True(client.VerifyHost(proof));
    }

    [Fact]
    public void Mot_de_passe_incorrect_ou_canal_different_refuse()
    {
        var binding = RandomNumberGenerator.GetBytes(32);
        var host = new PasswordHostExchange(PasswordVerifier.Create("secret", 1000), binding);
        var wrong = new PasswordClientExchange("Secret", host.Salt, host.Iterations, host.B, binding);
        Assert.Null(host.Verify(wrong.A, wrong.Proof));
        // Même mot de passe, mais preuve relayée depuis un autre canal (homme du milieu).
        var relayed = new PasswordClientExchange("secret", host.Salt, host.Iterations, host.B, RandomNumberGenerator.GetBytes(32));
        Assert.Null(host.Verify(relayed.A, relayed.Proof));
    }

    [Fact]
    public void Srp_refuse_une_valeur_publique_nulle()
    {
        var host = new PasswordHostExchange(PasswordVerifier.Create("secret", 1000), new byte[32]);
        Assert.Null(host.Verify([0], new byte[32]));
    }

    [Fact]
    public async Task Canal_chiffre_echange_et_authentifie()
    {
        var (a, b) = MemoryTransport.Pair();
        using DeviceIdentity client = DeviceIdentity.Create(), host = DeviceIdentity.Create();
        var accept = SecureChannel.AcceptAsync(b, host, default);
        var c = await SecureChannel.ConnectAsync(a, client, host.Id, null, default);
        var h = await accept;
        Assert.Equal(client.Id, h.PeerId);
        Assert.Equal(host.Id, c.PeerId);
        Assert.Equal(c.ChannelBinding, h.ChannelBinding);
        await c.SendAsync(Encoding.UTF8.GetBytes("bonjour"), default);
        Assert.Equal("bonjour", Encoding.UTF8.GetString((await h.ReceiveAsync(default))!));
    }

    [Fact]
    public async Task Hote_usurpe_refuse()
    {
        using DeviceIdentity client = DeviceIdentity.Create(), expected = DeviceIdentity.Create(), attacker = DeviceIdentity.Create();
        var (a, b) = MemoryTransport.Pair();
        _ = SecureChannel.AcceptAsync(b, attacker, default);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => SecureChannel.ConnectAsync(a, client, expected.Id, null, default));
    }

    [Fact]
    public async Task Cle_epinglee_differente_refusee()
    {
        using DeviceIdentity client = DeviceIdentity.Create(), host = DeviceIdentity.Create(), other = DeviceIdentity.Create();
        var (a, b) = MemoryTransport.Pair();
        _ = SecureChannel.AcceptAsync(b, host, default);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => SecureChannel.ConnectAsync(a, client, host.Id, other.PublicKey, default));
    }

    [Fact]
    public async Task Message_altere_en_transit_detecte()
    {
        var (a, b) = MemoryTransport.Pair();
        using DeviceIdentity client = DeviceIdentity.Create(), host = DeviceIdentity.Create();
        var accept = SecureChannel.AcceptAsync(b, host, default);
        var c = await SecureChannel.ConnectAsync(a, client, host.Id, null, default);
        var h = await accept;
        a.Tamper = p => p[0] ^= 1;
        await c.SendAsync(new byte[] { 1, 2, 3 }, default);
        await Assert.ThrowsAnyAsync<CryptographicException>(async () => await h.ReceiveAsync(default));
    }

    [Fact]
    public async Task Le_relais_ne_voit_jamais_le_contenu()
    {
        var (a, b) = MemoryTransport.Pair();
        using DeviceIdentity client = DeviceIdentity.Create(), host = DeviceIdentity.Create();
        var seen = new List<byte[]>();
        a.Tamper = p => { lock (seen) seen.Add((byte[])p.Clone()); };
        var accept = SecureChannel.AcceptAsync(b, host, default);
        var c = await SecureChannel.ConnectAsync(a, client, host.Id, null, default);
        await accept;
        await c.SendAsync(Encoding.UTF8.GetBytes("mot-de-passe-tres-secret"), default);
        Assert.All(seen, p => Assert.DoesNotContain("secret", Encoding.Latin1.GetString(p)));
        // L'identité du client voyage elle aussi chiffrée.
        Assert.All(seen, p => Assert.Equal(-1, p.AsSpan().IndexOf(client.PublicKey.AsSpan(30))));
    }

    [Fact]
    public void Tentatives_freinees_apres_cinq_echecs()
    {
        var clock = new FakeClock();
        var limiter = new AttemptLimiter(clock);
        for (var i = 0; i < 4; i++) limiter.Failed("x");
        Assert.Equal(TimeSpan.Zero, limiter.RetryAfter("x"));
        limiter.Failed("x");
        Assert.True(limiter.RetryAfter("x") >= TimeSpan.FromSeconds(29));
        Assert.Equal(TimeSpan.Zero, limiter.RetryAfter("y"));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.Zero, limiter.RetryAfter("x"));
        // Changer d'identité à chaque essai ne contourne pas le plafond global.
        for (var i = 0; i < 60; i++) limiter.Failed("id" + i);
        Assert.True(limiter.RetryAfter("nouveau") > TimeSpan.Zero);
    }

    [Fact]
    public void Journal_detecte_une_modification()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log");
        try
        {
            var log = new AuditLog(path);
            log.Write("Connexion", "123", "PC de Léa");
            log.Write("Fichier envoyé", "123", "PC de Léa", @"C:\a.txt");
            log.Write("Fin de session", "123");
            Assert.True(new AuditLog(path).VerifyChain());
            File.WriteAllText(path, File.ReadAllText(path).Replace("a.txt", "b.txt"));
            Assert.False(new AuditLog(path).VerifyChain());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Droits_verifies_pour_chaque_type_de_message()
    {
        byte[] Request(FileOp op) => Json.Write(new FileRequest(1, op, "C:\\x"));
        const SessionPermissions view = SessionPermissions.ViewScreen;
        Assert.True(PermissionGate.AllowsIncoming(MessageType.FrameAck, [], view));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.Mouse, [], view));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.TypeText, [], view));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.FileRequest, Request(FileOp.Download), view));
        Assert.True(PermissionGate.AllowsIncoming(MessageType.FileRequest, Request(FileOp.List), SessionPermissions.FileRead));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.FileRequest, Request(FileOp.Delete), SessionPermissions.FileRead));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.PowerRequest, Json.Write(new PowerRequest(PowerAction.Restart)), SessionPermissions.All & ~SessionPermissions.Power));
        Assert.False(PermissionGate.AllowsIncoming((MessageType)999, [], SessionPermissions.All));
        Assert.False(PermissionGate.AllowsOutgoing(MessageType.Clipboard, view));
        Assert.False(PermissionGate.AllowsOutgoing(MessageType.VideoFrame, SessionPermissions.FileRead));
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

/// <summary>Deux transports reliés en mémoire, avec possibilité d'altérer ou d'observer les paquets.</summary>
public sealed class MemoryTransport : ITransport
{
    private readonly System.Threading.Channels.Channel<byte[]> _inbox = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
    private MemoryTransport _peer = null!;
    public Action<byte[]>? Tamper;

    public static (MemoryTransport, MemoryTransport) Pair()
    {
        var (a, b) = (new MemoryTransport(), new MemoryTransport());
        (a._peer, b._peer) = (b, a);
        return (a, b);
    }

    public TransportKind Kind => TransportKind.Direct;
    public string Description => "mémoire";

    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        var copy = message.ToArray();
        Tamper?.Invoke(copy);
        return _peer._inbox.Writer.TryWrite(copy) ? ValueTask.CompletedTask : throw new IOException("fermé");
    }

    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        try { return await _inbox.Reader.ReadAsync(ct); } catch (System.Threading.Channels.ChannelClosedException) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        _inbox.Writer.TryComplete();
        _peer._inbox.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
