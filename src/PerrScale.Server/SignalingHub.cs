using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Signaling;

namespace PerrScale.Server;

/// <summary>Annuaire des machines en ligne et mise en relation. Ne voit ni mots de passe, ni contenu des sessions.</summary>
public sealed class SignalingHub(ServerOptions options, RelayTokens tokens, ILogger<SignalingHub> log)
{
    private sealed class Device(string id, byte[] publicKey)
    {
        public readonly string Id = id;
        public readonly byte[] PublicKey = publicKey;
        public readonly Channel<SignalMessage> Outbox = Channel.CreateBounded<SignalMessage>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        public readonly CancellationTokenSource Kicked = new();
        public bool AcceptsConnections;
        public volatile string[] Watched = [];
        public string? Code;
        public void Send(SignalMessage m) => Outbox.Writer.TryWrite(m);
    }

    private sealed record Presence(PresenceState State, HashSet<string> Watchers, DateTimeOffset Since, PresenceGuard Guard);
    private sealed record Pending(Device Controller, string Request, string TargetId, string Connection, string Session, DateTimeOffset Expires);

    private readonly ConcurrentDictionary<string, Device> _devices = new();
    private readonly ConcurrentDictionary<string, Presence> _presence = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly Dictionary<string, string> _codes = []; // première moitié d'un code → identifiant
    private readonly RateLimiter _registrations = new(60), _connects = new(30), _messages = new(600), _lookups = new(10);

    public int OnlineDevices => _devices.Count;

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        if (!_registrations.Allow(context.Connection.RemoteIpAddress?.ToString() ?? "?")) { context.Response.StatusCode = StatusCodes.Status429TooManyRequests; return; }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        Device? device = null;
        try
        {
            device = await RegisterAsync(socket, context.RequestAborted);
            if (device is not null) await RunAsync(device, socket, context.RequestAborted);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or InvalidDataException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            if (device is not null && _devices.TryRemove(new KeyValuePair<string, Device>(device.Id, device))) OnDisconnected(device);
        }
    }

    private async Task<Device?> RegisterAsync(WebSocket socket, CancellationToken aborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var nonce = RandomNumberGenerator.GetBytes(32);
        await SendAsync(socket, new SignalMessage(SignalType.Challenge) { Nonce = nonce }, cts.Token);
        var m = await ReceiveAsync(socket, cts.Token);

        async Task<Device?> RejectAsync(string error)
        {
            await SendAsync(socket, new SignalMessage(SignalType.Rejected) { Error = error }, cts.Token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, null, cts.Token);
            return null;
        }

        if (m is not { Type: SignalType.Register, PublicKey: { Length: < 200 } key, Signature: { } signature }) return await RejectAsync("Demande d'enregistrement invalide.");
        if (!string.IsNullOrEmpty(options.AccessKey) &&
            (m.AccessProof is null || !CryptographicOperations.FixedTimeEquals(m.AccessProof, SignalProof.Access(options.AccessKey, nonce))))
            return await RejectAsync("Clé d'accès au serveur incorrecte.");
        if (!DeviceIdentity.Verify(key, SignalProof.Register(nonce), signature)) return await RejectAsync("Signature invalide.");

        var device = new Device(DeviceId.FromPublicKey(key), key) { AcceptsConnections = m.AcceptsConnections == true };
        if (_devices.TryGetValue(device.Id, out var existing))
        {
            if (!existing.PublicKey.AsSpan().SequenceEqual(key)) return await RejectAsync("Identifiant déjà utilisé par une autre machine.");
            existing.Send(new SignalMessage(SignalType.Rejected) { Error = "Cette identité vient de se connecter depuis une autre instance." });
            existing.Outbox.Writer.TryComplete();
            existing.Kicked.CancelAfter(TimeSpan.FromSeconds(1));
        }
        _devices[device.Id] = device;
        if (existing is not null) SetCode(existing, null);
        await SendAsync(socket, new SignalMessage(SignalType.Registered)
        {
            Id = device.Id, StunPort = options.StunPort > 0 ? options.StunPort : null, StunServers = options.StunServers, Codes = true
        }, cts.Token);
        if (device.AcceptsConnections) { UpdatePresence(device.Id, m.State ?? PresenceState.Online, m.Watchers ?? [], m.Guard); SetCode(device, m.Code); }
        log.LogInformation("{Id} en ligne", device.Id);
        return device;
    }

    private async Task RunAsync(Device device, WebSocket socket, CancellationToken aborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted, device.Kicked.Token);
        var sender = Task.Run(async () =>
        {
            try { await foreach (var m in device.Outbox.Reader.ReadAllAsync(cts.Token)) await SendAsync(socket, m, cts.Token); }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
        });
        try
        {
            while (true)
            {
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                silence.CancelAfter(TimeSpan.FromSeconds(45));
                var m = await ReceiveAsync(socket, silence.Token);
                if (m is null) return;
                if (_messages.Allow(device.Id)) Handle(device, m);
            }
        }
        finally
        {
            device.Outbox.Writer.TryComplete();
            cts.Cancel();
            await sender;
        }
    }

    private void Handle(Device device, SignalMessage m)
    {
        switch (m.Type)
        {
            case SignalType.Ping: device.Send(new SignalMessage(SignalType.Pong)); break;

            case SignalType.State when device.AcceptsConnections && m.State is { } state and not PresenceState.Offline:
                UpdatePresence(device.Id, state, m.Watchers ?? [], m.Guard);
                SetCode(device, m.Code);
                break;

            case SignalType.Resolve when m is { Request: { Length: <= 64 } question, Code: { } code }:
                string? owner = null;
                var allowed = _lookups.Allow(device.Id);
                if (allowed) lock (_codes) _codes.TryGetValue(code, out owner);
                device.Send(owner is not null
                    ? new SignalMessage(SignalType.Resolved) { Request = question, Id = owner }
                    : new SignalMessage(SignalType.Failed) { Request = question, Error = allowed ? "Code inconnu ou déjà utilisé. Vérifiez-le, ou demandez-en un nouveau." : "Trop de codes essayés ; patientez une minute." });
                break;

            case SignalType.Watch when m.Ids is { Length: <= 500 } ids:
                device.Watched = ids;
                foreach (var id in ids) SendPresence(device, id);
                break;

            case SignalType.Connect: HandleConnect(device, m); break;

            case SignalType.Accept or SignalType.Refuse when m.Session is not null && _pending.TryGetValue(m.Session, out var p) && p.TargetId == device.Id:
                _pending.TryRemove(m.Session, out _);
                p.Controller.Send(m.Type == SignalType.Accept
                    ? new SignalMessage(SignalType.Accepted)
                    {
                        Request = p.Request, Session = p.Session, Connection = p.Connection, Candidates = Limit(m.Candidates),
                        RelayUrl = options.RelayUrl, RelayToken = tokens.Issue(p.Session, RelaySide.Controller)
                    }
                    : new SignalMessage(SignalType.Failed) { Request = p.Request, Error = "Connexion refusée par l'ordinateur distant." });
                break;

            // Le serveur ne fait que transmettre : c'est la machine destinataire qui vérifie la signature et ses droits.
            case SignalType.Wake when m is { Id: { } relay, MacAddresses.Length: > 0 and <= 16, Signature: not null } && _connects.Allow(device.Id):
                if (_devices.TryGetValue(relay, out var target))
                    target.Send(new SignalMessage(SignalType.Wake) { Id = device.Id, MacAddresses = m.MacAddresses, Time = m.Time, Signature = m.Signature });
                break;
        }
    }

    private void HandleConnect(Device controller, SignalMessage m)
    {
        if (m.Request is not { Length: <= 64 } request || m.Id is not { } targetId) return;
        void Fail(string error) => controller.Send(new SignalMessage(SignalType.Failed) { Request = request, Error = error });

        foreach (var old in _pending.Where(p => p.Value.Expires < DateTimeOffset.UtcNow)) _pending.TryRemove(old.Key, out _);
        if (!_connects.Allow(controller.Id)) { Fail("Trop de tentatives ; patientez une minute."); return; }
        if (!_devices.TryGetValue(targetId, out var target) || !target.AcceptsConnections) { Fail("Cet ordinateur est hors ligne."); return; }
        if (targetId == controller.Id) { Fail("Un ordinateur ne peut pas se connecter à lui-même."); return; }

        var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var connection = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        _pending[session] = new Pending(controller, request, targetId, connection, session, DateTimeOffset.UtcNow.AddSeconds(30));
        target.Send(new SignalMessage(SignalType.Incoming)
        {
            Id = controller.Id, Session = session, Connection = connection, Candidates = Limit(m.Candidates),
            RelayUrl = options.RelayUrl, RelayToken = tokens.Issue(session, RelaySide.Host)
        });
    }

    private static string[] Limit(string[]? candidates) => (candidates ?? []).Where(c => c.Length <= 64).Take(16).ToArray();

    // ---------------------------------------------------------------- codes de connexion

    /// <summary>Chaque hôte a au plus un code en cours. En cas de doublon, c'est le dernier arrivé qui en tire un autre.</summary>
    private void SetCode(Device device, string? code)
    {
        lock (_codes)
        {
            if (device.Code is { } old && old != code) { _codes.Remove(old); device.Code = null; }
            if (code is not { Length: 4 } || device.Code == code || !_devices.TryGetValue(device.Id, out var current) || current != device) return;
            if (_codes.TryAdd(code, device.Id)) device.Code = code;
            else device.Send(new SignalMessage(SignalType.CodeTaken));
        }
    }

    // ---------------------------------------------------------------- présence

    private void UpdatePresence(string id, PresenceState state, string[] watchers, PresenceGuard? guard)
    {
        _presence[id] = new Presence(state, [.. watchers.Take(500)], DateTimeOffset.UtcNow, (guard ?? PresenceGuard.None) & (PresenceGuard.Watching | PresenceGuard.Shielded));
        Broadcast(id);
    }

    private void OnDisconnected(Device device)
    {
        log.LogInformation("{Id} hors ligne", device.Id);
        SetCode(device, null);
        if (!device.AcceptsConnections) return;
        // Une machine qui a annoncé sa mise en veille reste « en veille » dans le tableau de bord.
        if (_presence.TryGetValue(device.Id, out var p) && p.State != PresenceState.Sleeping) _presence.TryRemove(device.Id, out _);
        foreach (var old in _presence.Where(x => x.Value.Since < DateTimeOffset.UtcNow.AddDays(-30) && !_devices.ContainsKey(x.Key))) _presence.TryRemove(old.Key, out _);
        Broadcast(device.Id);
    }

    private void Broadcast(string id)
    {
        foreach (var d in _devices.Values) if (d.Watched.Contains(id)) SendPresence(d, id);
    }

    private void SendPresence(Device watcher, string id)
    {
        var connected = _devices.TryGetValue(id, out var target) && target.AcceptsConnections;
        var state = connected ? PresenceState.Online : PresenceState.Offline;
        var guard = PresenceGuard.None;
        if (_presence.TryGetValue(id, out var p) && p.Watchers.Contains(watcher.Id) && (connected || p.State == PresenceState.Sleeping)) (state, guard) = (p.State, p.Guard);
        watcher.Send(new SignalMessage(SignalType.Presence) { Id = id, State = state, Guard = guard });
    }

    // ---------------------------------------------------------------- bas niveau

    private static ValueTask SendAsync(WebSocket socket, SignalMessage m, CancellationToken ct) =>
        socket.SendAsync(Json.Write(m).AsMemory(), WebSocketMessageType.Text, true, ct);

    private static async Task<SignalMessage?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length) throw new InvalidDataException("Message trop grand.");
            var r = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            length += r.Count;
            if (r.EndOfMessage) return Json.Read<SignalMessage>(buffer.AsSpan(0, length));
        }
    }
}
