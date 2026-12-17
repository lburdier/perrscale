using System.Collections.Concurrent;
using System.Security.Cryptography;
using PerrScale.Core;
using PerrScale.Core.Files;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Core.Transport;
using PerrScale.Desktop;

namespace PerrScale.Host;

public enum ApprovalKind { Connection, Enrollment }

/// <summary>Demande l'accord de la personne présente devant l'ordinateur.</summary>
public interface IHostApproval
{
    Task<bool> AskAsync(ApprovalKind kind, string peerId, string peerName, CancellationToken ct);
}

public sealed record SessionContext(int SessionId, string PeerId, string PeerName, SendMessage Send);

public sealed record HostEngineOptions
{
    public bool ServiceMode { get; init; }
    public IHostApproval? Approval { get; init; }
    public Func<SessionContext, IDesktopSession> DesktopFactory { get; init; } = c => new DesktopSession(c.Send);
}

public sealed record ActiveSession(int Id, string PeerId, string PeerName, string Path, TransportKind Kind, SessionPermissions Permissions, DateTimeOffset Since);

/// <summary>Côté contrôlé : authentifie les connexions entrantes et gère les sessions actives.</summary>
public sealed class HostEngine : IAsyncDisposable
{
    internal const int MaxSessions = 8;

    internal sealed class Ticket
    {
        public required string PeerId;
        public required AccessLevel Level;
        public required string PeerName;
        public bool InUse;
        public DateTimeOffset Expires;
    }

    private readonly ConcurrentDictionary<int, HostSession> _sessions = new();
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<SignalingClient> _signaling = [];
    private KeepAwake? _keepAwake;
    private int _nextSession;
    private PresenceState _state = PresenceState.Online;
    private PresenceGuard _guard;

    public HostEngine(DeviceIdentity identity, HostConfigStore config, AuditLog audit, HostEngineOptions options)
    {
        (Identity, Config, Audit, Options) = (identity, config, audit, options);
        config.Changed += OnConfigChanged;
        ApplyKeepAwake(config.Current);
    }

    public DeviceIdentity Identity { get; }
    public HostConfigStore Config { get; }
    public AuditLog Audit { get; }
    public HostEngineOptions Options { get; }
    internal AttemptLimiter Limiter { get; } = new();

    /// <summary>Code de connexion, valable une seule fois ; null quand il est désactivé (mode service).</summary>
    public string? AccessCode { get; private set; }
    private const int MaxCodeFailures = 5;
    private int _codeFailures;

    /// <summary>
    /// N'accepte que le code affiché et l'accord à l'écran. Sert quand le service est installé : lui seul gère alors
    /// le mot de passe permanent et les appareils de confiance.
    /// </summary>
    public bool AttendedOnly { get; set; }
    internal HostConfig Access => Restrict(Config.Current);
    private HostConfig Restrict(HostConfig c) => AttendedOnly ? c with { UnattendedEnabled = false } : c;
    public event Action? AccessCodeChanged;
    public event Action? SessionsChanged;

    public IReadOnlyList<ActiveSession> Sessions => _sessions.Values.Where(s => s.Info is not null).Select(s => s.Info!).OrderBy(s => s.Id).ToList();

    public void RegenerateAccessCode()
    {
        _codeFailures = 0;
        SetAccessCode(Core.Security.AccessCode.New());
    }

    public void DisableAccessCode() => SetAccessCode(null);

    /// <summary>Le serveur ne reçoit que la première moitié du code, qui lui sert à retrouver cet ordinateur.</summary>
    private void SetAccessCode(string? code)
    {
        AccessCode = code;
        SignalingClient[] clients;
        lock (_signaling) clients = [.. _signaling];
        foreach (var s in clients) _ = s.PublishCodeAsync(LookupKey);
        AccessCodeChanged?.Invoke();
    }

    private string? LookupKey => AccessCode is { } c ? Core.Security.AccessCode.LookupKey(c) : null;

    /// <summary>Essais comptés tous appareils confondus : changer d'identité ne donne pas droit à d'autres essais sur le même code.</summary>
    internal void CodeFailed()
    {
        if (AccessCode is not null && Interlocked.Increment(ref _codeFailures) >= MaxCodeFailures) RegenerateAccessCode();
    }

    // ---------------------------------------------------------------- signalisation

    public void Attach(SignalingClient signaling)
    {
        lock (_signaling) _signaling.Add(signaling);
        signaling.IncomingConnection += HandleIncomingAsync;
        signaling.WakeRequested += OnWakeRequested;
        signaling.CodeTaken += RegenerateAccessCode;
        _ = signaling.PublishCodeAsync(LookupKey);
        _ = signaling.PublishStateAsync(_state, TrustedIds);
        if (_guard != PresenceGuard.None) _ = signaling.PublishGuardAsync(_guard);
    }

    public void Detach(SignalingClient signaling)
    {
        lock (_signaling) _signaling.Remove(signaling);
        signaling.IncomingConnection -= HandleIncomingAsync;
        signaling.WakeRequested -= OnWakeRequested;
        signaling.CodeTaken -= RegenerateAccessCode;
    }

    private IEnumerable<string> TrustedIds => Config.Current.Trusted.Select(t => t.Id);

    public async Task SetStateAsync(PresenceState state)
    {
        _state = state;
        SignalingClient[] clients;
        lock (_signaling) clients = [.. _signaling];
        foreach (var s in clients) await s.PublishStateAsync(state, TrustedIds);
    }

    /// <summary>Annonce la garde et l'écran de verrouillage PerrScale aux appareils de confiance, par le serveur.</summary>
    public async Task SetGuardAsync(PresenceGuard guard)
    {
        if (guard == _guard) return;
        _guard = guard;
        SignalingClient[] clients;
        lock (_signaling) clients = [.. _signaling];
        foreach (var s in clients) await s.PublishGuardAsync(guard);
    }

    /// <summary>Sert de relais de réveil pour une machine endormie du même réseau, uniquement sur demande signée d'un appareil de confiance.</summary>
    private void OnWakeRequested(SignalMessage m)
    {
        if (m is not { Id: { } from, MacAddresses: { Length: > 0 and <= 16 } macs, Time: { } time, Signature: { } signature }) return;
        var device = Config.Current.Trusted.FirstOrDefault(t => t.Id == from);
        if (device is null || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time) > 120) return;
        if (!DeviceIdentity.Verify(device.PublicKey, SignalProof.Wake(Identity.Id, macs, time), signature)) return;
        Audit.Write("Réveil relayé", device.Id, device.Name, string.Join(", ", macs));
        _ = Task.Run(async () => { try { await WakeOnLan.SendAsync(macs); } catch (FormatException) { } });
    }

    /// <summary>Prend en charge une connexion du début à la fin ; se termine avec la session.</summary>
    public async Task HandleIncomingAsync(string announcedId, ITransport transport)
    {
        if (_sessions.Count >= MaxSessions || _cts.IsCancellationRequested) { await transport.DisposeAsync(); return; }
        var session = new HostSession(this, Interlocked.Increment(ref _nextSession), transport);
        _sessions[session.Id] = session;
        try { await session.RunAsync(_cts.Token); }
        finally
        {
            _sessions.TryRemove(session.Id, out _);
            NotifySessions();
        }
    }

    internal void NotifySessions() => SessionsChanged?.Invoke();

    // ---------------------------------------------------------------- tickets de reprise

    internal byte[] IssueTicket(string peerId, string peerName, AccessLevel level)
    {
        foreach (var old in _tickets.Where(t => !t.Value.InUse && t.Value.Expires < DateTimeOffset.UtcNow)) _tickets.TryRemove(old.Key, out _);
        var ticket = RandomNumberGenerator.GetBytes(32);
        _tickets[Key(ticket)] = new Ticket { PeerId = peerId, PeerName = peerName, Level = level, InUse = true };
        return ticket;
    }

    internal Ticket? RedeemTicket(byte[]? ticket, string peerId)
    {
        if (ticket is null || !_tickets.TryGetValue(Key(ticket), out var t) || t.PeerId != peerId) return null;
        if (!t.InUse && t.Expires < DateTimeOffset.UtcNow) return null;
        t.InUse = true;
        return t;
    }

    /// <summary>Coupure subie : le contrôleur a 15 minutes pour reprendre sans se réauthentifier. Fin voulue : ticket détruit.</summary>
    internal void ReleaseTicket(byte[] ticket, bool resumable)
    {
        if (!resumable) _tickets.TryRemove(Key(ticket), out _);
        else if (_tickets.TryGetValue(Key(ticket), out var t)) { t.Expires = DateTimeOffset.UtcNow.AddMinutes(15); t.InUse = false; }
    }

    private static string Key(byte[] ticket) => Convert.ToHexString(SHA256.HashData(ticket));

    // ---------------------------------------------------------------- révocation

    private void OnConfigChanged(HostConfig config)
    {
        ApplyKeepAwake(config);
        config = Restrict(config);
        foreach (var s in _sessions.Values) s.ReevaluateAccess(config);
        foreach (var (key, t) in _tickets)
            if (t.Level == AccessLevel.Trusted && (!config.UnattendedEnabled || config.Trusted.All(d => d.Id != t.PeerId))
                || t.Level == AccessLevel.Owner && !config.UnattendedEnabled) _tickets.TryRemove(key, out _);
        _ = SetStateAsync(_state);
    }

    private void ApplyKeepAwake(HostConfig config)
    {
        if (config.KeepAwake && _keepAwake is null) _keepAwake = new KeepAwake();
        else if (!config.KeepAwake) { _keepAwake?.Dispose(); _keepAwake = null; }
    }

    public async Task DisconnectAsync(int sessionId, string reason = "Déconnecté par l'ordinateur distant.")
    {
        if (_sessions.TryGetValue(sessionId, out var s)) await s.CloseAsync(reason, final: true);
    }

    public Task DisconnectAllAsync(string reason = "Déconnecté par l'ordinateur distant.") =>
        Task.WhenAll(_sessions.Values.Select(s => s.CloseAsync(reason, final: true)));

    public async ValueTask DisposeAsync()
    {
        Config.Changed -= OnConfigChanged;
        SignalingClient[] clients;
        lock (_signaling) clients = [.. _signaling];
        foreach (var s in clients) Detach(s);
        // Arrêt du programme ou de Windows : le contrôleur peut tenter de revenir (après un redémarrage, par exemple).
        await Task.WhenAll(_sessions.Values.Select(s => s.CloseAsync("L'ordinateur distant s'arrête ou redémarre.", final: false)));
        _cts.Cancel();
        // Chaque session écrit encore « Fin de session » dans le journal : partir avant ferait perdre cette ligne.
        for (var i = 0; i < 60 && !_sessions.IsEmpty; i++) await Task.Delay(50);
        _keepAwake?.Dispose();
    }

    internal HostInfo DescribeHost() => new(
        Environment.MachineName,
        $"Windows {(Environment.OSVersion.Version.Build >= 22000 ? "11" : "10")} ({Environment.OSVersion.Version.Build})",
        typeof(HostEngine).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
        Options.ServiceMode,
        WakeOnLan.LocalMacAddresses(),
        WakeOnLan.LocalNetworks().Select(n => n.Broadcast.ToString()).Distinct().ToArray(),
        AttendedOnly);
}
