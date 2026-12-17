using System.Collections.Concurrent;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Transport;

namespace PerrScale.Core.Signaling;

public sealed class SignalingException(string message) : Exception(message);

public sealed record ServerEndpoint(Uri Url, string? AccessKey)
{
    /// <summary>Accepte « exemple.fr », « https://exemple.fr », « wss://exemple.fr:8443 » ou « ws://192.168.1.10:5080 ».</summary>
    public static Uri? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim().TrimEnd('/');
        if (!text.Contains("://")) text = "wss://" + text;
        text = text.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase).Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "ws" or "wss" ? uri : null;
    }

    public Uri Path(string path) => new(Url.GetLeftPart(UriPartial.Path).TrimEnd('/') + path);
}

/// <summary>
/// Lien permanent avec le serveur : s'y enregistre avec sa clé d'identité, suit la présence des autres machines et
/// établit les connexions. Se reconnecte seul après une coupure, un changement de réseau ou une sortie de veille.
/// </summary>
public sealed class SignalingClient : IAsyncDisposable
{
    private static readonly TimeSpan PunchTimeout = TimeSpan.FromSeconds(3);
    private readonly DeviceIdentity _identity;
    private readonly ServerEndpoint _server;
    private readonly bool _acceptsConnections;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<SignalMessage>> _requests = new();
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _attempt;
    private TaskCompletionSource _retryNow = NewSignal();
    private string[] _watched = [], _watchers = [];
    private PresenceState _state = PresenceState.Online;
    private PresenceGuard _guard;
    private string? _code;
    private bool _serverKnowsCodes;
    private IReadOnlyList<(string, int)> _stun = [];
    private Task? _loop;

    public SignalingClient(DeviceIdentity identity, ServerEndpoint server, bool acceptsConnections)
    {
        (_identity, _server, _acceptsConnections) = (identity, server, acceptsConnections);
    }

    public bool IsConnected { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Permet de désactiver le P2P (diagnostic, réseau d'entreprise).</summary>
    public bool DirectConnectionsEnabled { get; set; } = true;

    public event Action? ConnectionChanged;
    public event Action<string, PresenceState>? PresenceChanged;
    /// <summary>Protections d'un ordinateur surveillé, annoncées avec sa présence. Aucune si l'on n'est pas parmi ses appareils de confiance.</summary>
    public event Action<string, PresenceGuard>? GuardChanged;
    public event Action<SignalMessage>? WakeRequested;
    /// <summary>Un autre ordinateur affiche déjà un code commençant de la même façon : il faut en tirer un nouveau.</summary>
    public event Action? CodeTaken;

    /// <summary>Connexion entrante établie : (identifiant annoncé par le serveur, transport).</summary>
    public event Func<string, ITransport, Task>? IncomingConnection;

    public void Start()
    {
        _loop = Task.Run(RunAsync);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Reconnect();

    /// <summary>À appeler après une sortie de veille : n'attend pas l'expiration de l'ancienne connexion.</summary>
    public void Reconnect()
    {
        try { _attempt?.Cancel(); } catch (ObjectDisposedException) { }
        _retryNow.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task RunAsync()
    {
        var delay = 1;
        while (!_cts.IsCancellationRequested)
        {
            _retryNow = NewSignal();
            using (_attempt = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                try
                {
                    await ConnectOnceAsync(_attempt.Token);
                    delay = 1;
                    LastError = "Connexion au serveur interrompue.";
                }
                catch (SignalingException e) { LastError = e.Message; delay = Math.Max(delay, 15); }
                catch (Exception e) when (e is WebSocketException or IOException or InvalidDataException or OperationCanceledException or SocketException)
                {
                    if (IsConnected) delay = 1;
                    LastError = e is WebSocketException ? "Serveur injoignable." : "Connexion au serveur interrompue.";
                }
            }
            _socket = null;
            SetConnected(false);
            foreach (var r in _requests.Values) r.TrySetException(new SignalingException("Connexion au serveur interrompue."));
            if (_cts.IsCancellationRequested) return;
            await Task.WhenAny(_retryNow.Task, Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()), _cts.Token));
            delay = Math.Min(delay * 2, 15);
        }
    }

    private void SetConnected(bool value)
    {
        IsConnected = value;
        ConnectionChanged?.Invoke();
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(_server.Path("/ws"), timeout.Token);
            var challenge = await ReceiveAsync(socket, timeout.Token);
            if (challenge is not { Type: SignalType.Challenge, Nonce.Length: >= 16 }) throw new SignalingException("Ce serveur n'est pas un serveur PerrScale.");
            await SendAsync(socket, new SignalMessage(SignalType.Register)
            {
                PublicKey = _identity.PublicKey,
                Signature = _identity.Sign(SignalProof.Register(challenge.Nonce)),
                AccessProof = string.IsNullOrEmpty(_server.AccessKey) ? null : SignalProof.Access(_server.AccessKey, challenge.Nonce),
                AcceptsConnections = _acceptsConnections,
                State = _state,
                Guard = _guard,
                Watchers = _watchers,
                Code = _code
            }, timeout.Token);
            var registered = await ReceiveAsync(socket, timeout.Token);
            if (registered?.Type != SignalType.Registered) throw new SignalingException(registered?.Error ?? "Enregistrement refusé par le serveur.");
            _stun = StunServers(registered);
            _serverKnowsCodes = registered.Codes == true;
        }

        _socket = socket;
        LastError = null;
        SetConnected(true);
        if (_watched.Length > 0) await SendAsync(socket, new SignalMessage(SignalType.Watch) { Ids = _watched }, ct);

        var heartbeat = HeartbeatAsync(socket, ct);
        try
        {
            while (true)
            {
                // Le serveur répond à nos pings toutes les 15 s : 40 s de silence = connexion morte.
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                silence.CancelAfter(TimeSpan.FromSeconds(40));
                var message = await ReceiveAsync(socket, silence.Token);
                if (message is null) return;
                Dispatch(message);
            }
        }
        finally
        {
            socket.Abort();
            await heartbeat;
        }
    }

    private async Task HeartbeatAsync(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                await SendAsync(socket, new SignalMessage(SignalType.Ping), ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
    }

    private IReadOnlyList<(string, int)> StunServers(SignalMessage registered)
    {
        var list = new List<(string, int)>();
        if (registered.StunPort is > 0 and <= 65535) list.Add((_server.Url.Host, registered.StunPort.Value));
        foreach (var s in registered.StunServers ?? [])
        {
            var colon = s.LastIndexOf(':');
            if (colon > 0 && int.TryParse(s[(colon + 1)..], out var port)) list.Add((s[..colon], port));
        }
        return list.Take(4).ToList();
    }

    private void Dispatch(SignalMessage m)
    {
        switch (m.Type)
        {
            case SignalType.Presence when m.Id is not null && m.State is not null:
                PresenceChanged?.Invoke(m.Id, m.State.Value);
                GuardChanged?.Invoke(m.Id, m.Guard ?? PresenceGuard.None);
                break;
            case SignalType.Accepted or SignalType.Failed or SignalType.Resolved when m.Request is not null && _requests.TryRemove(m.Request, out var pending): pending.TrySetResult(m); break;
            case SignalType.Incoming when _acceptsConnections: _ = Task.Run(() => AcceptAsync(m)); break;
            case SignalType.Wake: WakeRequested?.Invoke(m); break;
            case SignalType.CodeTaken: CodeTaken?.Invoke(); break;
        }
    }

    // ---------------------------------------------------------------- présence

    public Task WatchAsync(IEnumerable<string> ids)
    {
        _watched = ids.Distinct().Take(500).ToArray();
        return TrySendAsync(new SignalMessage(SignalType.Watch) { Ids = _watched });
    }

    /// <param name="watchers">Seuls ces appareils voient l'état détaillé (verrouillé, en veille) ; les autres voient en ligne / hors ligne.</param>
    public Task PublishStateAsync(PresenceState state, IEnumerable<string> watchers)
    {
        _state = state;
        _watchers = watchers.Distinct().Take(500).ToArray();
        return SendStateAsync();
    }

    /// <summary>Annonce aux appareils de confiance la garde et l'écran de verrouillage PerrScale.</summary>
    public Task PublishGuardAsync(PresenceGuard guard)
    {
        _guard = guard;
        return SendStateAsync();
    }

    /// <summary>Publie la première moitié du code affiché, ou null quand il n'y en a plus.</summary>
    public Task PublishCodeAsync(string? key)
    {
        _code = key;
        return SendStateAsync();
    }

    private Task SendStateAsync() => TrySendAsync(new SignalMessage(SignalType.State) { State = _state, Guard = _guard, Watchers = _watchers, Code = _code });

    /// <summary>Demande à une machine allumée du même réseau local d'émettre le paquet de réveil.</summary>
    public Task<bool> RequestWakeAsync(string relayDevice, string[] macs)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return TrySendAsync(new SignalMessage(SignalType.Wake)
        {
            Id = relayDevice, MacAddresses = macs, Time = time, Signature = _identity.Sign(SignalProof.Wake(relayDevice, macs, time))
        });
    }

    // ---------------------------------------------------------------- connexions

    /// <summary>Après une coupure, le lien avec le serveur revient souvent dans les secondes qui suivent : autant l'attendre.</summary>
    private async Task WaitConnectedAsync(CancellationToken ct)
    {
        for (var i = 0; i < 80 && !IsConnected; i++) await Task.Delay(100, ct);
        if (!IsConnected) throw new SignalingException(LastError ?? "Non connecté au serveur.");
    }

    private async Task<SignalMessage> AskAsync(SignalMessage question, string silence, CancellationToken ct)
    {
        var pending = new TaskCompletionSource<SignalMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requests[question.Request!] = pending;
        try
        {
            if (!await TrySendAsync(question)) throw new SignalingException("Non connecté au serveur.");
            SignalMessage answer;
            try { answer = await pending.Task.WaitAsync(TimeSpan.FromSeconds(12), ct); }
            catch (TimeoutException) { throw new SignalingException(silence); }
            return answer.Type == SignalType.Failed ? throw new SignalingException(answer.Error ?? "Connexion refusée.") : answer;
        }
        finally { _requests.TryRemove(question.Request!, out _); }
    }

    /// <summary>Identifiant de l'ordinateur qui affiche ce code. Seule la première moitié du code part vers le serveur.</summary>
    public async Task<string> ResolveCodeAsync(string code, CancellationToken ct)
    {
        await WaitConnectedAsync(ct);
        if (!_serverKnowsCodes) throw new SignalingException("Ce serveur ne sait pas encore se servir des codes : mettez-le à jour, ou saisissez l'identifiant à 12 chiffres.");
        var answer = await AskAsync(new SignalMessage(SignalType.Resolve) { Request = Guid.NewGuid().ToString("N"), Code = AccessCode.LookupKey(code) }, "Le serveur ne répond pas.", ct);
        return DeviceId.Parse(answer.Id) ?? throw new SignalingException("Réponse du serveur invalide.");
    }

    public async Task<ITransport> ConnectAsync(string targetId, CancellationToken ct)
    {
        await WaitConnectedAsync(ct);
        var udp = HolePuncher.CreateSocket();
        var keepUdp = false;
        try
        {
            var candidates = DirectConnectionsEnabled ? await HolePuncher.GatherCandidatesAsync(udp, _stun, ct) : [];
            var answer = await AskAsync(new SignalMessage(SignalType.Connect) { Request = Guid.NewGuid().ToString("N"), Id = targetId, Candidates = [.. candidates] }, "L'ordinateur distant ne répond pas.", ct);

            if (candidates.Count > 0 && answer.Candidates is { Length: > 0 } && TryConnectionId(answer, out var connection)
                && await HolePuncher.PunchAsync(udp, connection, answer.Candidates, controlling: true, PunchTimeout, ct) is { } peer)
            {
                keepUdp = true;
                return new RudpTransport(udp, peer, connection);
            }
            return await OpenRelayAsync(answer, ct);
        }
        finally
        {
            if (!keepUdp) udp.Dispose();
        }
    }

    private async Task AcceptAsync(SignalMessage incoming)
    {
        if (incoming is not { Id: { } from, Session: { } session, RelayToken: not null }) return;
        var udp = HolePuncher.CreateSocket();
        var keepUdp = false;
        ITransport? transport = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var direct = DirectConnectionsEnabled && incoming.Candidates is { Length: > 0 };
            var candidates = direct ? await HolePuncher.GatherCandidatesAsync(udp, _stun, cts.Token) : [];
            await TrySendAsync(new SignalMessage(SignalType.Accept) { Session = session, Candidates = [.. candidates] });

            // Les deux chemins sont préparés en parallèle ; c'est le contrôleur qui tranche.
            using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var punch = direct && TryConnectionId(incoming, out var connection)
                ? HolePuncher.PunchAsync(udp, connection, incoming.Candidates!, controlling: false, PunchTimeout + TimeSpan.FromSeconds(4), punchCts.Token)
                : Task.FromResult<System.Net.IPEndPoint?>(null);
            var relay = OpenRelayAsync(incoming, cts.Token);
            var relayReady = WaitFirstMessageAsync(relay, cts.Token);

            var first = await Task.WhenAny(punch, relayReady);
            if (first == punch && await punch is { } peer)
            {
                TryConnectionId(incoming, out connection);
                transport = new RudpTransport(udp, peer, connection);
                keepUdp = true;
                _ = DiscardAsync(relayReady);
            }
            else
            {
                transport = await relayReady;
                punchCts.Cancel();
                try { await punch; } catch (OperationCanceledException) { }
            }
            if (transport is null) return;
            if (IncomingConnection is { } handler) { var t = transport; transport = null; await handler(from, t); }
        }
        catch (Exception e) when (e is OperationCanceledException or SignalingException or WebSocketException or IOException or SocketException) { }
        finally
        {
            if (!keepUdp) udp.Dispose();
            if (transport is not null) await transport.DisposeAsync();
        }
    }

    private static async Task DiscardAsync(Task<ITransport?> task)
    {
        try { if (await task is { } t) await t.DisposeAsync(); }
        catch (Exception e) when (e is OperationCanceledException or SignalingException or WebSocketException or IOException or SocketException) { }
    }

    private static async Task<ITransport?> WaitFirstMessageAsync(Task<ITransport> opening, CancellationToken ct)
    {
        var relay = await opening;
        try
        {
            var first = await relay.ReceiveAsync(ct);
            if (first is not null) return new PrefetchedTransport(relay, first);
        }
        catch { await relay.DisposeAsync(); throw; }
        await relay.DisposeAsync();
        return null;
    }

    private static bool TryConnectionId(SignalMessage m, out ulong id) =>
        ulong.TryParse(m.Connection, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id);

    private async Task<ITransport> OpenRelayAsync(SignalMessage m, CancellationToken ct)
    {
        var url = ServerEndpoint.Normalize(m.RelayUrl) is { } custom ? new ServerEndpoint(custom, null).Path("/relay") : _server.Path("/relay");
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + m.RelayToken);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(url, timeout.Token);
            return new WebSocketTransport(socket, url.Host);
        }
        catch (Exception e)
        {
            socket.Dispose();
            if (e is WebSocketException or OperationCanceledException && !ct.IsCancellationRequested) throw new SignalingException("Ni connexion directe, ni relais disponible.");
            throw;
        }
    }

    // ---------------------------------------------------------------- bas niveau

    private async Task<bool> TrySendAsync(SignalMessage m)
    {
        if (_socket is not { State: WebSocketState.Open } socket) return false;
        try { await SendAsync(socket, m, _cts.Token); return true; }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { return false; }
    }

    private async Task SendAsync(WebSocket socket, SignalMessage m, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { await socket.SendAsync(Json.Write(m), WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    private static async Task<SignalMessage?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length) throw new InvalidDataException("Message de signalisation trop grand.");
            var r = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            length += r.Count;
            if (r.EndOfMessage) return Json.Read<SignalMessage>(buffer.AsSpan(0, length));
        }
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
    }

    /// <summary>Remet en tête le premier message, déjà lu pour savoir quel chemin le contrôleur a choisi.</summary>
    private sealed class PrefetchedTransport(ITransport inner, byte[] first) : ITransport
    {
        private byte[]? _first = first;
        public TransportKind Kind => inner.Kind;
        public string Description => inner.Description;
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct) => inner.SendAsync(message, ct);
        public ValueTask<byte[]?> ReceiveAsync(CancellationToken ct) =>
            Interlocked.Exchange(ref _first, null) is { } m ? ValueTask.FromResult<byte[]?>(m) : inner.ReceiveAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
