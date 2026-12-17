using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using PerrScale.Core.Files;
using PerrScale.Core.Identity;
using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Rendering;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Core.Transport;

namespace PerrScale.Client;

public enum SessionState { Connecting, Authenticating, WaitingApproval, Connected, Reconnecting, Closed }

public sealed record PasswordAnswer(string? Password, bool AskApproval);

/// <summary>Demande à l'utilisateur ce qu'il faut pour s'authentifier. Renvoyer null annule la connexion.</summary>
public interface ICredentialPrompt
{
    Task<PasswordAnswer?> AskPasswordAsync(string? previousError, bool passwordAvailable, bool approvalAvailable, CancellationToken ct);
    Task<string?> AskMfaAsync(bool previousRejected, CancellationToken ct);
}

public sealed record SessionStats(TransportKind Kind, string Path, double PingMs, double ReceivedMbps, double SentMbps, double FramesPerSecond);

public sealed class AuthenticationCanceledException(string message) : Exception(message);

/// <summary>Établit la connexion vers l'hôte ; isolé pour que les tests puissent s'en passer du réseau.</summary>
public delegate Task<ITransport> TransportFactory(CancellationToken ct);

/// <summary>Session côté contrôleur : se connecte, s'authentifie, reçoit l'image et se reconnecte seule après une coupure.</summary>
public sealed class RemoteSession : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly TransportFactory _connect;
    private readonly string _clientName;
    private readonly ICredentialPrompt _prompt;
    private readonly CancellationTokenSource _cts = new();
    private readonly FrameDecoder _decoder = new();
    private TaskCompletionSource _retryNow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MuxConnection? _mux;
    private byte[]? _ticket;
    private byte[]? _pinnedKey;
    private ViewSettings _view = new(null, QualityMode.Auto, 30);
    private Task? _loop;
    private double _ping;
    private int _frames;

    public RemoteSession(DeviceIdentity identity, TransportFactory connect, string targetId, byte[]? pinnedKey, string clientName, ICredentialPrompt prompt)
    {
        (_identity, _connect, TargetId, _pinnedKey, _clientName, _prompt) = (identity, connect, targetId, pinnedKey, clientName, prompt);
    }

    public string TargetId { get; }
    public SessionState State { get; private set; } = SessionState.Connecting;
    public AuthResult? Access { get; private set; }
    public ScreenInfo? Screen { get; private set; }
    public FileClient? Files { get; private set; }

    public event Action<SessionState, string?>? StateChanged;
    /// <summary>Premier contact réussi ou reconnexion : résultat et clé d'identité vérifiée de l'hôte.</summary>
    public event Action<AuthResult, byte[]>? Authenticated;
    public event Action<ScreenInfo>? ScreenChanged;
    public event Action<DesktopState>? DesktopStateChanged;
    public event Action<CursorShapeMessage>? CursorShapeChanged;
    public event Action<int, int>? CursorMoved;
    public event Action<ClipboardContent>? ClipboardReceived;
    public event Action<PowerResult>? PowerCompleted;
    public event Action<string>? UnlockFailed;
    public event Action<ShieldResult>? ShieldCompleted;
    public event Action<EnrollResult>? EnrollCompleted;
    public event Action<RenderLaunched>? RenderLaunched;
    public event Action<HealthReport>? HealthReceived;
    public event Action<PerfSample>? PerfReceived;
    public event Action<ActivityReport>? ActivityReceived;
    public event Action<ScreenPowerReport>? ScreenPowerReceived;
    public event Action<ScreenPowerCommandResult>? ScreenPowerSet;
    public event Action<SessionStats>? StatsUpdated;

    /// <summary>Affiche l'image ; l'accusé de réception part quand la tâche se termine, ce qui règle la cadence de l'hôte.</summary>
    public Func<RemoteImage, IReadOnlyList<FrameRect>, Task>? Render { get; set; }

    /// <summary>Faux : session sans écran, pour le serveur de rendu. Les images ne sont pas acquittées, et l'hôte cesse vite d'en envoyer.</summary>
    public bool Watch { get; init; } = true;

    private readonly ConcurrentDictionary<int, TaskCompletionSource<ServeReply>> _serving = new();
    private int _serveId;

    public void Start() => _loop = Task.Run(RunAsync);

    /// <summary>Relance immédiatement une reconnexion en attente.</summary>
    public void RetryNow() => _retryNow.TrySetResult();

    private void SetState(SessionState state, string? message = null)
    {
        State = state;
        StateChanged?.Invoke(state, message);
    }

    private async Task RunAsync()
    {
        var everConnected = false;
        var delay = 1;
        while (!_cts.IsCancellationRequested)
        {
            string reason;
            try
            {
                SetState(everConnected ? SessionState.Reconnecting : SessionState.Connecting);
                var goodbye = await ConnectOnceAsync(() => { everConnected = true; delay = 1; });
                if (goodbye is { Final: true }) { SetState(SessionState.Closed, goodbye.Reason); return; }
                reason = goodbye?.Reason ?? "Connexion perdue.";
            }
            catch (AuthenticationCanceledException e) { SetState(SessionState.Closed, e.Message); return; }
            catch (CryptographicException e) when (!everConnected) { SetState(SessionState.Closed, "Échec de la vérification de sécurité : " + e.Message); return; }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception e) when (e is SignalingException or IOException or InvalidDataException or CryptographicException or OperationCanceledException or WebSocketException or SocketException)
            {
                reason = e is OperationCanceledException ? "L'ordinateur distant ne répond plus." : e.Message;
            }
            if (!everConnected) { SetState(SessionState.Closed, reason); return; }

            _retryNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SetState(SessionState.Reconnecting, $"{reason} Nouvelle tentative dans {delay} s…");
            await Task.WhenAny(_retryNow.Task, Task.Delay(TimeSpan.FromSeconds(delay), _cts.Token));
            delay = Math.Min(delay * 2, 15);
        }
        SetState(SessionState.Closed);
    }

    private async Task<Goodbye?> ConnectOnceAsync(Action connected)
    {
        var ct = _cts.Token;
        var transport = await _connect(ct);
        MuxConnection? mux = null;
        FileClient? files = null;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = new List<Task>();
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(15));
                mux = new MuxConnection(await SecureChannel.ConnectAsync(transport, _identity, TargetId, _pinnedKey, handshake.Token));
            }
            SetState(SessionState.Authenticating);
            Access = await AuthenticateAsync(mux, ct);
            _ticket = Access.Ticket;
            _pinnedKey = mux.Secure.PeerPublicKey;

            var active = mux;
            files = new FileClient((lane, type, body) => active.SendAsync(lane, type, body));
            (_mux, Files) = (mux, files);
            connected();
            Authenticated?.Invoke(Access, mux.Secure.PeerPublicKey);
            SetState(SessionState.Connected);
            await SendAsync(MessageType.ViewSettings, Json.Write(_view));

            var frames = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true, SingleWriter = true });
            workers.Add(Task.Run(() => DecodeLoopAsync(frames.Reader, active, session.Token)));
            workers.Add(Task.Run(() => StatsLoopAsync(active, transport, session.Token)));

            while (true)
            {
                InMessage? m;
                using (var silence = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    silence.CancelAfter(TimeSpan.FromSeconds(8)); // l'hôte répond à nos pings chaque seconde
                    m = await mux.ReceiveAsync(silence.Token);
                }
                if (m is null) return null;
                if (m.Type == MessageType.Goodbye) return Json.Read<Goodbye>(m.Body);
                if (m.Type == MessageType.VideoFrame) { if (Watch) frames.Writer.TryWrite(m.Body); }
                else Dispatch(m, files);
            }
        }
        finally
        {
            _mux = null;
            Files = null;
            foreach (var waiting in _serving.Values) waiting.TrySetException(new IOException("La connexion à l'ordinateur a été coupée."));
            files?.Abort();
            session.Cancel();
            await Task.WhenAll(workers);
            if (mux is not null) await mux.DisposeAsync(); else await transport.DisposeAsync();
        }
    }

    private void Dispatch(InMessage m, FileClient files)
    {
        switch (m.Type)
        {
            case MessageType.Pong when m.Body.Length == 8: _ping = Stopwatch.GetElapsedTime(BitConverter.ToInt64(m.Body)).TotalMilliseconds; break;
            case MessageType.ScreenInfo:
                Screen = Json.Read<ScreenInfo>(m.Body);
                ScreenChanged?.Invoke(Screen);
                break;
            case MessageType.DesktopState:
                var desktop = Json.Read<DesktopState>(m.Body);
                if (desktop.Status == DesktopStatus.Switching) files.Abort(); // changement de session Windows : transferts perdus
                DesktopStateChanged?.Invoke(desktop);
                break;
            case MessageType.CursorShape: CursorShapeChanged?.Invoke(CursorShapeMessage.Read(m.Body)); break;
            case MessageType.CursorPosition when m.Body.Length == 8: CursorMoved?.Invoke(BitConverter.ToInt32(m.Body), BitConverter.ToInt32(m.Body, 4)); break;
            case MessageType.Clipboard: ClipboardReceived?.Invoke(ClipboardContent.Read(m.Body)); break;
            case MessageType.UnlockFailed: UnlockFailed?.Invoke(Json.Read<UnlockFailed>(m.Body).Error); break;
            case MessageType.PowerResult: PowerCompleted?.Invoke(Json.Read<PowerResult>(m.Body)); break;
            case MessageType.ShieldResult: ShieldCompleted?.Invoke(Json.Read<ShieldResult>(m.Body)); break;
            case MessageType.HealthReport: HealthReceived?.Invoke(Json.Read<HealthReport>(m.Body)); break;
            case MessageType.ScreenPowerReport: ScreenPowerReceived?.Invoke(Json.Read<ScreenPowerReport>(m.Body)); break;
            case MessageType.ScreenPowerSetResult: ScreenPowerSet?.Invoke(Json.Read<ScreenPowerCommandResult>(m.Body)); break;
            case MessageType.ActivityReport: ActivityReceived?.Invoke(Json.Read<ActivityReport>(m.Body)); break;
            case MessageType.PerfReport: PerfReceived?.Invoke(Json.Read<PerfSample>(m.Body)); break;
            case MessageType.RenderLaunched: RenderLaunched?.Invoke(Json.Read<RenderLaunched>(m.Body)); break;
            case MessageType.RenderServed:
                var served = Json.Read<ServeReply>(m.Body);
                if (_serving.TryGetValue(served.Id, out var asked)) asked.TrySetResult(served);
                break;
            case MessageType.EnrollResult: EnrollCompleted?.Invoke(Json.Read<EnrollResult>(m.Body)); break;
            case MessageType.FileResponse or MessageType.FileChunk or MessageType.FileAck: files.Handle(m.Type, m.Body); break;
        }
    }

    private async Task DecodeLoopAsync(ChannelReader<byte[]> frames, MuxConnection mux, CancellationToken ct)
    {
        try
        {
            await foreach (var body in frames.ReadAllAsync(ct))
            {
                var frame = VideoFrame.Read(body);
                var rects = _decoder.Apply(frame);
                if (Render is { } render) await render(_decoder.Image!, rects);
                Interlocked.Increment(ref _frames);
                await mux.SendAsync(Lane.Control, MessageType.FrameAck, BitConverter.GetBytes(frame.Id), ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
        catch (InvalidDataException) { await mux.DisposeAsync(); } // image malformée : on coupe
    }

    private async Task StatsLoopAsync(MuxConnection mux, ITransport transport, CancellationToken ct)
    {
        try
        {
            long received = mux.BytesReceived, sent = mux.BytesSent;
            var last = Stopwatch.GetTimestamp();
            while (true)
            {
                await mux.SendAsync(Lane.Control, MessageType.Ping, BitConverter.GetBytes(Stopwatch.GetTimestamp()), ct);
                await Task.Delay(1000, ct);
                var seconds = Stopwatch.GetElapsedTime(last).TotalSeconds;
                last = Stopwatch.GetTimestamp();
                long r = mux.BytesReceived, s = mux.BytesSent;
                StatsUpdated?.Invoke(new SessionStats(transport.Kind, transport.Description, _ping, (r - received) * 8 / seconds / 1e6, (s - sent) * 8 / seconds / 1e6, Interlocked.Exchange(ref _frames, 0) / seconds));
                (received, sent) = (r, s);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
    }

    // ---------------------------------------------------------------- authentification

    private async Task<AuthResult> AuthenticateAsync(MuxConnection mux, CancellationToken ct)
    {
        var offer = await ExpectAsync<AuthOffer>(mux, MessageType.AuthOffer, ct);
        string? error = null;
        while (true)
        {
            AuthRequest request;
            string? password = null;
            if (_ticket is not null) { request = new(AuthMethod.Ticket, _clientName, _ticket); _ticket = null; }
            else if (offer.Trusted) { request = new(AuthMethod.Trusted, _clientName); offer = offer with { Trusted = false }; }
            else
            {
                if (!offer.Password && !offer.Approval) throw new AuthenticationCanceledException("Cet ordinateur n'accepte aucune connexion pour le moment.");
                var answer = await _prompt.AskPasswordAsync(error, offer.Password, offer.Approval, ct) ?? throw new AuthenticationCanceledException("Connexion annulée.");
                password = answer.Password;
                request = new(answer.AskApproval ? AuthMethod.Approval : AuthMethod.Password, _clientName);
            }
            await SendAsync(mux, MessageType.AuthRequest, request, ct);

            PasswordClientExchange[] exchanges = [];
            var hostVerified = request.Method != AuthMethod.Password;
            while (true)
            {
                var m = await mux.ReceiveAsync(ct) ?? throw new IOException("L'ordinateur distant a fermé la connexion pendant l'authentification.");
                switch (m.Type)
                {
                    case MessageType.AuthChallenge when password is not null:
                        var challenge = Json.Read<AuthChallenge>(m.Body);
                        if (challenge.Challenges.Length > 4) throw new InvalidDataException("Défi d'authentification invalide.");
                        exchanges = [.. challenge.Challenges.Select(c =>
                            new PasswordClientExchange(c.TemporaryCode ? AccessCode.Normalize(password) : password, c.Salt, c.Iterations, c.B, mux.Secure.ChannelBinding))];
                        await SendAsync(mux, MessageType.AuthProof, new AuthProof([.. exchanges.Select(e => new PasswordProof(e.A, e.Proof))]), ct);
                        continue;

                    case MessageType.AuthMfaRequired:
                        var mfa = Json.Read<AuthMfaRequired>(m.Body);
                        if (!hostVerified) { VerifyHost(exchanges, mfa.HostProof); hostVerified = true; }
                        var code = await _prompt.AskMfaAsync(mfa.PreviousCodeRejected, ct) ?? throw new AuthenticationCanceledException("Connexion annulée.");
                        await SendAsync(mux, MessageType.AuthMfa, new AuthMfa(code), ct);
                        continue;

                    case MessageType.AuthWaiting: SetState(SessionState.WaitingApproval, Json.Read<AuthWaiting>(m.Body).Reason); continue;

                    case MessageType.AuthResult:
                        var result = Json.Read<AuthResult>(m.Body);
                        if (result.Ok)
                        {
                            if (!hostVerified) VerifyHost(exchanges, result.HostProof);
                            return result;
                        }
                        if (!result.CanRetry)
                            throw new AuthenticationCanceledException(result.RetryAfterSeconds > 0 ? $"{result.Error} (dans {Math.Ceiling(result.RetryAfterSeconds / 60.0)} min)" : result.Error ?? "Accès refusé.");
                        error = request.Method is AuthMethod.Ticket ? null : result.Error;
                        break;

                    case MessageType.Goodbye: throw new AuthenticationCanceledException(Json.Read<Goodbye>(m.Body).Reason);
                    default: continue;
                }
                break;
            }
        }
    }

    private static void VerifyHost(PasswordClientExchange[] exchanges, HostProof? proof)
    {
        if (proof is null || proof.Index < 0 || proof.Index >= exchanges.Length || !exchanges[proof.Index].VerifyHost(proof.Proof))
            throw new CryptographicException("L'ordinateur distant n'a pas prouvé qu'il connaît le mot de passe.");
    }

    private static async Task<T> ExpectAsync<T>(MuxConnection mux, MessageType type, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var m = await mux.ReceiveAsync(timeout.Token) ?? throw new IOException("L'ordinateur distant a fermé la connexion.");
        return m.Type == type ? Json.Read<T>(m.Body) : throw new InvalidDataException("Réponse inattendue.");
    }

    private static ValueTask SendAsync<T>(MuxConnection mux, MessageType type, T body, CancellationToken ct) => mux.SendAsync(Lane.Control, type, Json.Write(body), ct);

    // ---------------------------------------------------------------- commandes

    private async Task SendAsync(MessageType type, ReadOnlyMemory<byte> body, Lane lane = Lane.Control)
    {
        if (_mux is not { } mux) return;
        try { await mux.SendAsync(lane, type, body); } catch (IOException) { /* la boucle principale gère la reconnexion */ }
    }

    public Task SendMouseAsync(MouseMessage m) => SendAsync(MessageType.Mouse, m.Write());
    public Task SendKeyAsync(KeyMessage k) => SendAsync(MessageType.Key, k.Write());
    public Task ReleaseKeysAsync() => SendAsync(MessageType.ReleaseKeys, ReadOnlyMemory<byte>.Empty);
    public Task TypeTextAsync(string text) => SendAsync(MessageType.TypeText, Encoding.UTF8.GetBytes(text));
    public Task SendClipboardAsync(ClipboardContent c) => SendAsync(MessageType.Clipboard, c.Write(), Lane.Bulk);
    public Task PowerAsync(PowerAction action) => SendAsync(MessageType.PowerRequest, Json.Write(new PowerRequest(action)));
    public Task ShieldAsync(bool on, ShieldStyle style = ShieldStyle.Default) => SendAsync(MessageType.Shield, Json.Write(new ShieldRequest(on) { Style = style }));
    public Task WatchInputAsync(bool on) => SendAsync(MessageType.ShieldWatch, Json.Write(new ShieldWatchRequest(on)));
    public Task UnlockAsync(string secret) => SendAsync(MessageType.Unlock, Json.Write(new UnlockRequest(secret)));
    /// <summary>Demande, ou arrête, l'envoi d'un relevé des performances par seconde. Sans effet sur un hôte 1.0.5 ou antérieur.</summary>
    public Task WatchPerfAsync(bool on) => SendAsync(MessageType.PerfRequest, new byte[] { (byte)(on ? 1 : 0) });
    /// <summary>Suit l'utilisation du clavier et de la souris physiques. Sans réponse sur un hôte 1.0.5 ou antérieur.</summary>
    /// <summary>Suit l'état allumé ou éteint des moniteurs. Sans réponse sur un hôte 1.0.6 ou antérieur.</summary>
    /// <param name="name">Nom Windows de l'écran ; null pour tous.</param>
    public Task SetScreenPowerAsync(string? name, bool on) => SendAsync(MessageType.ScreenPowerSet, Json.Write(new ScreenPowerCommand(name, on)));

    public Task WatchScreenPowerAsync() => SendAsync(MessageType.ScreenPowerRequest, ReadOnlyMemory<byte>.Empty);
    public Task WatchActivityAsync() => SendAsync(MessageType.ActivityRequest, ReadOnlyMemory<byte>.Empty);
    public Task RequestHealthAsync() => SendAsync(MessageType.HealthRequest, ReadOnlyMemory<byte>.Empty);
    public Task LaunchRenderAsync(RenderLaunch launch) => SendAsync(MessageType.RenderLaunch, Json.Write(launch));

    /// <summary>Une demande au serveur de rendu de l'hôte. Une réponse portant une erreur est rendue telle quelle.</summary>
    public async Task<ServeReply> ServeAsync(ServeRequest request, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _serveId);
        var answer = new TaskCompletionSource<ServeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _serving[id] = answer;
        try
        {
            if (_mux is not { } mux) throw new IOException("La connexion à l'ordinateur est coupée.");
            await mux.SendAsync(Lane.Control, MessageType.RenderServe, Json.Write(request with { Id = id }), ct);
            using var _ = ct.Register(() => answer.TrySetCanceled(ct));
            return await answer.Task;
        }
        finally { _serving.TryRemove(id, out _); }
    }
    public Task EnrollAsync() => SendAsync(MessageType.EnrollRequest, ReadOnlyMemory<byte>.Empty);

    public Task SetViewAsync(ViewSettings view)
    {
        _view = view; // réappliqué après une reconnexion
        return SendAsync(MessageType.ViewSettings, Json.Write(view));
    }

    public ViewSettings View => _view;

    public async ValueTask DisposeAsync()
    {
        await SendAsync(MessageType.Goodbye, Json.Write(new Goodbye("Le contrôleur a quitté la session.", true)));
        if (_mux is not null) await Task.Delay(100); // laisse partir l'au revoir
        _cts.Cancel();
        if (_loop is not null) try { await _loop; } catch (OperationCanceledException) { }
        _decoder.Dispose();
    }
}
