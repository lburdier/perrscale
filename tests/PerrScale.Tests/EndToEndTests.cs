using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using PerrScale.Client;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Core.Transport;
using PerrScale.Desktop;
using PerrScale.Host;
using Xunit.Abstractions;

namespace PerrScale.Tests;

/// <summary>Vrai serveur, vrai hôte et vrai contrôleur sur cette machine ; seul le bureau est simulé, sauf mention contraire.</summary>
public sealed class Lab : IAsyncDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("perrscale-lab").FullName;
    private readonly List<IAsyncDisposable> _owned = [];
    public WebApplication Server { get; private set; } = null!;
    public ServerEndpoint Endpoint { get; private set; } = null!;
    public int StunPort { get; private set; }
    public DeviceIdentity HostIdentity { get; } = DeviceIdentity.Create();
    public DeviceIdentity ClientIdentity { get; } = DeviceIdentity.Create();
    public HostEngine Host { get; private set; } = null!;
    public SignalingClient HostSignaling { get; private set; } = null!;
    public SignalingClient ClientSignaling { get; private set; } = null!;
    public AuditLog Audit { get; private set; } = null!;
    public ConcurrentBag<FakeDesktop> Desktops { get; } = [];
    public string Dir => _dir;

    public static async Task<Lab> StartAsync(Func<HostConfig, HostConfig>? config = null, bool direct = true, IHostApproval? approval = null, bool realDesktop = false, string? accessKey = "clé de test", Func<SessionContext, IDesktopSession>? desktop = null)
    {
        var lab = new Lab { StunPort = FreeUdpPort() };
        await lab.StartServerAsync("http://127.0.0.1:0", accessKey);
        lab.Audit = new AuditLog(Path.Combine(lab._dir, "journal.log"));
        var store = new HostConfigStore(Path.Combine(lab._dir, "host.bin"), new DpapiProtector(false));
        if (config is not null) store.Update(c => config(c));
        lab.Host = new HostEngine(lab.HostIdentity, store, lab.Audit, new HostEngineOptions
        {
            Approval = approval,
            DesktopFactory = c => { if (desktop is not null) return desktop(c); if (realDesktop) return new DesktopSession(c.Send); var d = new FakeDesktop(c.Send); lab.Desktops.Add(d); return d; }
        });
        lab.Host.RegenerateAccessCode();
        lab.HostSignaling = lab.Signaling(lab.HostIdentity, true, direct);
        lab.Host.Attach(lab.HostSignaling);
        lab.HostSignaling.Start();
        lab.ClientSignaling = lab.Signaling(lab.ClientIdentity, false, direct);
        lab.ClientSignaling.Start();
        await Wait.Until(() => lab.HostSignaling.IsConnected && lab.ClientSignaling.IsConnected, "connexion au serveur");
        return lab;
    }

    public async Task StartServerAsync(string url, string? accessKey)
    {
        Server = ServerApp.Build(["--urls", url], o => { o.AccessKey = accessKey; o.StunPort = StunPort; });
        await Server.StartAsync();
        var address = Server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Endpoint = new ServerEndpoint(ServerEndpoint.Normalize(address)!, accessKey);
    }

    private static int FreeUdpPort()
    {
        using var s = new UdpClient(0);
        return ((IPEndPoint)s.Client.LocalEndPoint!).Port;
    }

    public SignalingClient Signaling(DeviceIdentity identity, bool host, bool direct = true)
    {
        var s = new SignalingClient(identity, Endpoint, host) { DirectConnectionsEnabled = direct };
        _owned.Add(s);
        return s;
    }

    public RemoteSession Session(Prompt prompt, SignalingClient? signaling = null, DeviceIdentity? identity = null)
    {
        signaling ??= ClientSignaling;
        var s = new RemoteSession(identity ?? ClientIdentity, ct => signaling.ConnectAsync(HostIdentity.Id, ct), HostIdentity.Id, null, "Portable de test", prompt);
        _owned.Insert(0, s);
        return s;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var o in _owned) await o.DisposeAsync();
        await Host.DisposeAsync();
        Host.Config.Dispose();
        await Server.DisposeAsync();
        Directory.Delete(_dir, true);
    }
}

public sealed class FakeDesktop(Core.Files.SendMessage send) : IDesktopSession
{
    public ConcurrentQueue<(MessageType Type, byte[] Body)> Received { get; } = new();
    public bool Disposed;
    public Core.Files.SendMessage Send => send;
    public void Start() => _ = send(Lane.Control, MessageType.ScreenInfo, Json.Write(new ScreenInfo([new MonitorInfo(0, "Test", 0, 0, 640, 480, true)], 0)));
    public ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body) { Received.Enqueue((type, body.ToArray())); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
}

public sealed class Prompt : ICredentialPrompt
{
    public Queue<string?> Passwords { get; } = new();
    public Func<string?>? Mfa { get; init; }
    public bool AskApproval { get; init; }
    public int PasswordAsked, MfaAsked;

    public Prompt(params string?[] passwords) { foreach (var p in passwords) Passwords.Enqueue(p); }

    public Task<PasswordAnswer?> AskPasswordAsync(string? previousError, bool passwordAvailable, bool approvalAvailable, CancellationToken ct)
    {
        PasswordAsked++;
        if (AskApproval) return Task.FromResult<PasswordAnswer?>(new(null, true));
        return Task.FromResult(Passwords.TryDequeue(out var p) && p is not null ? new PasswordAnswer(p, false) : null);
    }

    public Task<string?> AskMfaAsync(bool previousRejected, CancellationToken ct) { MfaAsked++; return Task.FromResult(Mfa?.Invoke()); }
}

public sealed class Approval(bool answer) : IHostApproval
{
    public int Asked;
    public Task<bool> AskAsync(ApprovalKind kind, string peerId, string peerName, CancellationToken ct) { Asked++; return Task.FromResult(answer); }
}

public static class Wait
{
    public static async Task Until(Func<bool> condition, string what, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Délai dépassé : " + what);
            await Task.Delay(20);
        }
    }
}

public class EndToEndTests(ITestOutputHelper output)
{
    private static HostConfig Unattended(HostConfig c) => c with { UnattendedEnabled = true, UnattendedPassword = PasswordVerifier.Create("motdepa5", 1000) };

    private static (RemoteSession Session, ConcurrentQueue<(SessionState State, string? Message)> States) Track(RemoteSession s)
    {
        var states = new ConcurrentQueue<(SessionState, string?)>();
        s.StateChanged += (st, m) => states.Enqueue((st, m));
        return (s, states);
    }

    private static Task Connected(RemoteSession s) => Wait.Until(() => s.State is SessionState.Connected or SessionState.Closed, "session établie");

    [Theory]
    [InlineData(true, TransportKind.Direct)]
    [InlineData(false, TransportKind.Relay)]
    public async Task Connexion_par_code_temporaire(bool direct, TransportKind expected)
    {
        await using var lab = await Lab.StartAsync(direct: direct);
        var (s, states) = Track(lab.Session(new Prompt("mauvais", lab.Host.AccessCode!.ToLowerInvariant().Replace("-", " "))));
        s.Start();
        await Connected(s);
        Assert.Equal(SessionState.Connected, s.State);
        Assert.Equal(expected, lab.Host.Sessions.Single().Kind);
        await Wait.Until(() => s.Screen is not null, "description de l'écran");
        await s.SendMouseAsync(new MouseMessage(MouseKind.Move, 0, false, 100, 200, 0));
        await Wait.Until(() => lab.Desktops.Single().Received.Any(r => r.Type == MessageType.Mouse), "souris reçue");
        Assert.Contains(lab.Audit.ReadAll(), e => e.Event == "Mot de passe incorrect");
        Assert.Contains(lab.Audit.ReadAll(), e => e.Event == "Connexion" && e.PeerId == lab.ClientIdentity.Id);
        await s.DisposeAsync();
        await Wait.Until(() => lab.Desktops.Single().Disposed && lab.Host.Sessions.Count == 0, "session libérée");
        Assert.True(lab.Audit.VerifyChain());
    }

    [Fact]
    public async Task Mot_de_passe_permanent_second_facteur_puis_appareil_de_confiance()
    {
        var secret = Totp.NewSecret();
        await using var lab = await Lab.StartAsync(c => Unattended(c) with { TotpSecret = secret });
        long offset = -1;
        string Code() => Totp.Compute(secret, Totp.StepAt(DateTimeOffset.UtcNow) + offset);

        var first = lab.Session(new Prompt("motdepa5") { Mfa = Code });
        EnrollResult? enrolled = null;
        first.EnrollCompleted += r => enrolled = r;
        first.Start();
        await Connected(first);
        Assert.Equal(SessionState.Connected, first.State);
        Assert.True(first.Access!.CanEnroll);
        await first.EnrollAsync();
        await Wait.Until(() => enrolled is not null, "enregistrement");
        Assert.True(enrolled!.Ok);
        await first.DisposeAsync();

        // L'appareil est reconnu : plus de mot de passe, mais toujours le second facteur.
        offset = 0;
        var prompt = new Prompt { Mfa = Code };
        var second = lab.Session(prompt);
        second.Start();
        await Connected(second);
        Assert.Equal(SessionState.Connected, second.State);
        Assert.Equal((0, 1), (prompt.PasswordAsked, prompt.MfaAsked));
    }

    [Fact]
    public async Task Second_facteur_incorrect_refuse()
    {
        await using var lab = await Lab.StartAsync(c => Unattended(c) with { TotpSecret = Totp.NewSecret() });
        var (s, states) = Track(lab.Session(new Prompt("motdepa5") { Mfa = () => "000000" }));
        s.Start();
        await Connected(s);
        Assert.Equal(SessionState.Closed, s.State);
        Assert.Contains("vérification", states.Last().Message);
        Assert.Empty(lab.Desktops);
    }

    [Fact]
    public async Task Revocation_coupe_la_session_immediatement_et_definitivement()
    {
        await using var lab = await Lab.StartAsync(c => Unattended(c).WithTrusted(new TrustedDevice("?", [], "?", SessionPermissions.All, default)));
        lab.Host.Config.Update(c => (c with { Trusted = [] }).WithTrusted(new TrustedDevice(lab.ClientIdentity.Id, lab.ClientIdentity.PublicKey, "Portable", SessionPermissions.All, DateTimeOffset.Now)));
        var (s, states) = Track(lab.Session(new Prompt()));
        s.Start();
        await Connected(s);
        Assert.Equal(SessionState.Connected, s.State);
        lab.Host.Config.Update(c => c.Without(lab.ClientIdentity.Id));
        await Wait.Until(() => s.State == SessionState.Closed, "fermeture", 3);
        Assert.Contains("révoqué", states.Last().Message);

        var again = lab.Session(new Prompt());
        again.Start();
        await Connected(again);
        Assert.Equal(SessionState.Closed, again.State);
    }

    [Fact]
    public async Task Droits_restreints_appliques_par_l_hote()
    {
        await using var lab = await Lab.StartAsync(c => c with { DefaultPermissions = SessionPermissions.ViewScreen });
        var s = lab.Session(new Prompt(lab.Host.AccessCode));
        ClipboardContent? clipboard = null;
        s.ClipboardReceived += c => clipboard = c;
        s.Start();
        await Connected(s);
        await s.SendMouseAsync(default);
        await s.SendKeyAsync(new KeyMessage(30, 65, false, true));
        await s.PowerAsync(PowerAction.Shutdown);
        var error = await Assert.ThrowsAsync<IOException>(() => s.Files!.ListAsync(""));
        Assert.Contains("Droit", error.Message);
        await lab.Desktops.Single().Send(Lane.Bulk, MessageType.Clipboard, ClipboardContent.FromText("secret").Write());
        await Task.Delay(300);
        Assert.All(lab.Desktops.Single().Received, r => Assert.True(r.Type is MessageType.ViewSettings or MessageType.FrameAck));
        Assert.Null(clipboard);
    }

    [Fact]
    public async Task Accord_a_l_ecran_accepte_ou_refuse()
    {
        var yes = new Approval(true);
        await using (var lab = await Lab.StartAsync(approval: yes))
        {
            var s = lab.Session(new Prompt { AskApproval = true });
            s.Start();
            await Connected(s);
            Assert.Equal(SessionState.Connected, s.State);
            Assert.Equal(1, yes.Asked);
        }
        await using (var lab = await Lab.StartAsync(approval: new Approval(false)))
        {
            var (s, states) = Track(lab.Session(new Prompt { AskApproval = true }));
            s.Start();
            await Connected(s);
            Assert.Equal(SessionState.Closed, s.State);
            Assert.Contains("refusé", states.Last().Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reconnexion_automatique_sans_ressaisie(bool direct)
    {
        await using var lab = await Lab.StartAsync(direct: direct);
        var prompt = new Prompt(lab.Host.AccessCode);
        var (s, states) = Track(lab.Session(prompt));
        s.Start();
        await Connected(s);
        // Coupure brutale côté serveur ; en P2P, la session directe doit y survivre.
        var url = lab.Endpoint.Url.ToString().Replace("ws://", "http://");
        await lab.Server.StopAsync(new CancellationTokenSource(500).Token);
        await lab.Server.DisposeAsync();
        if (direct)
        {
            await Task.Delay(1500);
            Assert.Equal(SessionState.Connected, s.State);
            await lab.StartServerAsync(url, lab.Endpoint.AccessKey);
            return;
        }
        await Wait.Until(() => s.State == SessionState.Reconnecting, "coupure détectée");
        await lab.StartServerAsync(url, lab.Endpoint.AccessKey);
        await Wait.Until(() => s.State == SessionState.Connected, "reconnexion", 60);
        Assert.Equal(1, prompt.PasswordAsked);
        Assert.Contains(lab.Audit.ReadAll(), e => e.Event == "Reconnexion");
    }

    [Fact]
    public async Task Deconnexion_par_l_hote_sans_reconnexion_possible()
    {
        await using var lab = await Lab.StartAsync();
        var s = lab.Session(new Prompt(lab.Host.AccessCode));
        s.Start();
        await Connected(s);
        await lab.Host.DisconnectAllAsync();
        await Wait.Until(() => s.State == SessionState.Closed, "fermeture", 3);
        await Task.Delay(500);
        Assert.Empty(lab.Host.Sessions);
    }

    [Fact]
    public async Task Plusieurs_controleurs_simultanes()
    {
        await using var lab = await Lab.StartAsync();
        var sessions = new List<RemoteSession>();
        for (var i = 0; i < 3; i++)
        {
            var identity = DeviceIdentity.Create();
            var signaling = lab.Signaling(identity, false);
            signaling.Start();
            await Wait.Until(() => signaling.IsConnected, "signalisation");
            var s = lab.Session(new Prompt(lab.Host.AccessCode), signaling, identity);
            s.Start();
            await Connected(s); // le code change dès qu'il a servi
            sessions.Add(s);
        }
        Assert.All(sessions, s => Assert.Equal(SessionState.Connected, s.State));
        Assert.Equal(3, lab.Host.Sessions.Count);
    }

    [Fact]
    public async Task Presence_detaillee_reservee_aux_appareils_de_confiance()
    {
        await using var lab = await Lab.StartAsync(Unattended);
        var seen = new ConcurrentDictionary<string, PresenceState>();
        lab.ClientSignaling.PresenceChanged += (id, st) => seen[id] = st;
        await lab.ClientSignaling.WatchAsync([lab.HostIdentity.Id, "999999999999"]);
        await Wait.Until(() => seen.Count == 2, "présence");
        Assert.Equal(PresenceState.Online, seen[lab.HostIdentity.Id]);
        Assert.Equal(PresenceState.Offline, seen["999999999999"]);
        await lab.Host.SetStateAsync(PresenceState.Locked);
        await Task.Delay(300);
        Assert.Equal(PresenceState.Online, seen[lab.HostIdentity.Id]); // inconnu : ne sait pas que la session est verrouillée

        lab.Host.Config.Update(c => c.WithTrusted(new TrustedDevice(lab.ClientIdentity.Id, lab.ClientIdentity.PublicKey, "x", SessionPermissions.All, default)));
        await Wait.Until(() => seen[lab.HostIdentity.Id] == PresenceState.Locked, "état verrouillé");
        await lab.Host.SetStateAsync(PresenceState.Sleeping);
        await Wait.Until(() => seen[lab.HostIdentity.Id] == PresenceState.Sleeping, "état en veille");
        await lab.HostSignaling.DisposeAsync();
        await Task.Delay(300);
        Assert.Equal(PresenceState.Sleeping, seen[lab.HostIdentity.Id]); // reste « en veille » une fois déconnecté
    }

    [Fact]
    public async Task La_garde_n_est_annoncee_qu_aux_appareils_de_confiance()
    {
        await using var lab = await Lab.StartAsync(Unattended);
        var seen = new ConcurrentDictionary<string, PresenceGuard>();
        lab.ClientSignaling.GuardChanged += (id, g) => seen[id] = g;
        await lab.Host.SetGuardAsync(PresenceGuard.Watching);
        await lab.ClientSignaling.WatchAsync([lab.HostIdentity.Id]);
        await Wait.Until(() => seen.ContainsKey(lab.HostIdentity.Id), "présence");
        await Task.Delay(300);
        Assert.Equal(PresenceGuard.None, seen[lab.HostIdentity.Id]); // inconnu : n'en sait rien

        lab.Host.Config.Update(c => c.WithTrusted(new TrustedDevice(lab.ClientIdentity.Id, lab.ClientIdentity.PublicKey, "x", SessionPermissions.All, default)));
        await Wait.Until(() => seen[lab.HostIdentity.Id] == PresenceGuard.Watching, "garde annoncée");
        await lab.Host.SetGuardAsync(PresenceGuard.Watching | PresenceGuard.Shielded);
        await Wait.Until(() => seen[lab.HostIdentity.Id] == (PresenceGuard.Watching | PresenceGuard.Shielded), "verrou annoncé");
        await lab.Host.SetStateAsync(PresenceState.Sleeping);
        await lab.HostSignaling.DisposeAsync();
        await Task.Delay(300);
        Assert.Equal(PresenceGuard.Watching | PresenceGuard.Shielded, seen[lab.HostIdentity.Id]); // en veille, la garde tient toujours

        // Reconnecté après une coupure : il annonce de nouveau sa garde, sans attendre de changement.
        var again = lab.Signaling(lab.HostIdentity, true);
        lab.Host.Attach(again);
        await lab.Host.SetStateAsync(PresenceState.Online);
        await lab.Host.SetGuardAsync(PresenceGuard.None);
        again.Start();
        await Wait.Until(() => seen[lab.HostIdentity.Id] == PresenceGuard.None, "garde arrêtée");
    }

    [Fact]
    public async Task Cle_de_serveur_incorrecte_refusee()
    {
        await using var lab = await Lab.StartAsync();
        await using var intruder = new SignalingClient(DeviceIdentity.Create(), lab.Endpoint with { AccessKey = "fausse" }, false);
        intruder.Start();
        await Wait.Until(() => intruder.LastError is not null, "refus");
        Assert.False(intruder.IsConnected);
        Assert.Contains("Clé d'accès", intruder.LastError);
        using var http = new HttpClient();
        var relay = await http.GetAsync(lab.Endpoint.Url.ToString().Replace("ws://", "http://") + "relay");
        Assert.Equal(HttpStatusCode.Unauthorized, relay.StatusCode);
    }

    [Fact]
    public async Task Reveil_relaye_uniquement_pour_un_appareil_de_confiance()
    {
        await using var lab = await Lab.StartAsync(Unattended);
        Assert.True(await lab.ClientSignaling.RequestWakeAsync(lab.HostIdentity.Id, ["02:00:00:00:00:01"]));
        await Task.Delay(400);
        Assert.DoesNotContain(lab.Audit.ReadAll(), e => e.Event == "Réveil relayé");
        lab.Host.Config.Update(c => c.WithTrusted(new TrustedDevice(lab.ClientIdentity.Id, lab.ClientIdentity.PublicKey, "x", SessionPermissions.All, default)));
        await lab.ClientSignaling.RequestWakeAsync(lab.HostIdentity.Id, ["02:00:00:00:00:01"]);
        await Wait.Until(() => lab.Audit.ReadAll().Any(e => e.Event == "Réveil relayé"), "réveil relayé");
    }

    [Fact]
    public void Paquet_de_reveil()
    {
        var p = Core.WakeOnLan.MagicPacket("01:23:45:67:89:AB");
        Assert.Equal(102, p.Length);
        Assert.Equal("FFFFFFFFFFFF0123456789AB", Convert.ToHexString(p.AsSpan(0, 12)));
        Assert.Equal("0123456789AB", Convert.ToHexString(p.AsSpan(96)));
    }

    /// <summary>Bout en bout complet : capture réelle de cet écran, chiffrement, P2P ou relais, décodage, et transfert de fichier en parallèle.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bureau_reel_diffuse_pendant_un_transfert(bool direct)
    {
        if (Monitors.Enumerate().Length == 0) return;
        await using var lab = await Lab.StartAsync(direct: direct, realDesktop: true);
        var s = lab.Session(new Prompt(lab.Host.AccessCode));
        var frames = 0;
        RemoteImage? image = null;
        SessionStats? stats = null;
        s.Render = (i, _) => { image = i; Interlocked.Increment(ref frames); return Task.CompletedTask; };
        s.StatsUpdated += x => stats = x;
        s.Start();
        await Connected(s);
        Assert.Equal(SessionState.Connected, s.State);
        await Wait.Until(() => frames > 0 && s.Screen is not null, "première image");
        var monitor = s.Screen!.Monitors.Single(m => m.Id == s.Screen.Current);
        Assert.Equal((monitor.Width, monitor.Height), (image!.Width, image.Height));

        var source = Path.Combine(lab.Dir, "gros.bin");
        var data = new byte[30_000_000];
        new Random(5).NextBytes(data);
        await File.WriteAllBytesAsync(source, data);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await s.Files!.UploadAsync(source, Path.Combine(lab.Dir, "reçu.bin"), false);
        output.WriteLine($"{(direct ? "P2P" : "relais")} : 30 Mo en {watch.Elapsed.TotalSeconds:F1} s, {frames} images, ping {stats?.PingMs:F1} ms");
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(lab.Dir, "reçu.bin")));
        await Wait.Until(() => stats is not null, "statistiques");
        Assert.Equal(direct ? TransportKind.Direct : TransportKind.Relay, stats!.Kind);
    }

    [Fact]
    public async Task Etat_du_serveur_expose()
    {
        await using var lab = await Lab.StartAsync();
        using var http = new HttpClient();
        var health = await http.GetFromJsonAsync<Dictionary<string, object>>(lab.Endpoint.Url.ToString().Replace("ws://", "http://") + "health");
        Assert.Equal("2", health!["devices"].ToString());
    }
}
