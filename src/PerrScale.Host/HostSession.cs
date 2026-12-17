using System.Security.Cryptography;
using PerrScale.Core.Protocol;
using PerrScale.Core.Rendering;
using PerrScale.Core.Security;
using PerrScale.Core.Transport;
using PerrScale.Desktop;

namespace PerrScale.Host;

/// <summary>Comment l'accès a été obtenu ; détermine la révocation et le droit d'enregistrer l'appareil.</summary>
public enum AccessLevel
{
    /// <summary>Code de connexion ou accord donné à l'écran.</summary>
    Attended,
    /// <summary>Mot de passe permanent défini par le propriétaire.</summary>
    Owner,
    /// <summary>Appareil de confiance reconnu par sa clé.</summary>
    Trusted
}

internal sealed class HostSession(HostEngine engine, int id, ITransport transport)
{
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromMinutes(3), SilenceTimeout = TimeSpan.FromSeconds(20);
    private const int MaxAttempts = 5;

    private sealed record Grant(AccessLevel Level, SessionPermissions Permissions, string PeerName, byte[]? Ticket, HostProof? Proof);

    private readonly CancellationTokenSource _closing = new();
    private MuxConnection? _mux;
    private Grant? _grant;
    private bool _resumable = true;

    public int Id => id;
    public ActiveSession? Info { get; private set; }

    private string PeerId => _mux!.Secure.PeerId;
    private byte[] PeerKey => _mux!.Secure.PeerPublicKey;

    public async Task RunAsync(CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, _closing.Token);
        var ct = linked.Token;
        IDesktopSession? desktop = null;
        byte[]? ticket = null;
        try
        {
            SecureChannel channel;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(15));
                channel = await SecureChannel.AcceptAsync(transport, engine.Identity, handshake.Token);
            }
            _mux = new MuxConnection(channel);

            using (var auth = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                auth.CancelAfter(AuthTimeout);
                _grant = await AuthenticateAsync(auth.Token);
            }
            if (_grant is null) return;

            ticket = _grant.Ticket ?? engine.IssueTicket(PeerId, _grant.PeerName, _grant.Level);
            Info = new ActiveSession(id, PeerId, _grant.PeerName, transport.Description, transport.Kind, _grant.Permissions, DateTimeOffset.Now);
            engine.Audit.Write(_grant.Ticket is null ? "Connexion" : "Reconnexion", PeerId, _grant.PeerName,
                $"{Describe(_grant.Level)} ; {(transport.Kind == TransportKind.Direct ? "directe" : "relais")} ({transport.Description}) ; droits : {_grant.Permissions}");
            TouchTrusted();
            await SendAsync(MessageType.AuthResult, new AuthResult(true, HostProof: _grant.Proof, Ticket: ticket, Permissions: _grant.Permissions, Host: engine.DescribeHost(),
                DeviceTrusted: engine.Access.FindTrusted(PeerKey) is not null, CanEnroll: CanEnroll));
            engine.NotifySessions();

            desktop = engine.Options.DesktopFactory(new SessionContext(id, PeerId, _grant.PeerName, SendFromDesktopAsync));
            desktop.Start();
            await ReceiveLoopAsync(desktop, ct);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException or CryptographicException) { }
        finally
        {
            if (Info is { } info)
            {
                engine.Audit.Write("Fin de session", info.PeerId, info.PeerName, $"durée {DateTimeOffset.Now - info.Since:hh\\:mm\\:ss}");
                Info = null;
            }
            if (ticket is not null) engine.ReleaseTicket(ticket, _resumable);
            if (desktop is not null) await desktop.DisposeAsync();
            if (_mux is not null) await _mux.CloseGracefullyAsync(); else await transport.DisposeAsync();
        }
    }

    private static string Describe(AccessLevel level) => level switch
    {
        AccessLevel.Owner => "mot de passe permanent",
        AccessLevel.Trusted => "appareil de confiance",
        _ => "assistance ponctuelle"
    };

    // ---------------------------------------------------------------- authentification

    private async Task<Grant?> AuthenticateAsync(CancellationToken ct)
    {
        var config = engine.Access;
        var trusted = config.UnattendedEnabled ? config.FindTrusted(PeerKey) : null;
        await SendAsync(MessageType.AuthOffer, new AuthOffer(trusted is not null, engine.AccessCode is not null || Unattended(config) is not null, engine.Options.Approval is not null));

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var request = await ExpectAsync<AuthRequest>(MessageType.AuthRequest, ct);
            var name = Clean(request.ClientName);
            var last = attempt == MaxAttempts;
            config = engine.Access;

            switch (request.Method)
            {
                case AuthMethod.Ticket when engine.RedeemTicket(request.Ticket, PeerId) is { } t:
                    return new Grant(t.Level, PermissionsFor(t.Level, config), t.PeerName, request.Ticket, null);

                case AuthMethod.Trusted when config.UnattendedEnabled && config.FindTrusted(PeerKey) is { } device:
                    var skipMfa = device.MfaUntil > DateTimeOffset.UtcNow;
                    if (!skipMfa && !await CheckMfaAsync(config, null, ct)) return null;
                    return new Grant(AccessLevel.Trusted, device.Permissions, device.Name, null, null);

                case AuthMethod.Password:
                    var wait = engine.Limiter.RetryAfter(PeerId);
                    if (wait > TimeSpan.Zero)
                    {
                        engine.Audit.Write("Connexion refusée", PeerId, name, "trop de tentatives");
                        await RefuseAsync("Trop de tentatives incorrectes. Réessayez plus tard.", retry: false, (int)Math.Ceiling(wait.TotalSeconds));
                        return null;
                    }
                    if (await CheckPasswordAsync(config, ct) is { } ok)
                    {
                        engine.Limiter.Succeeded(PeerId);
                        if (ok.Level == AccessLevel.Owner && !await CheckMfaAsync(config, ok.Proof, ct)) return null;
                        if (ok.Level == AccessLevel.Attended && config.ConfirmAttended && !await ApproveAsync(ApprovalKind.Connection, name, ct)) break;
                        if (ok.Level == AccessLevel.Attended) engine.RegenerateAccessCode(); // un code ne sert qu'une fois ; les reconnexions passent par un ticket
                        return new Grant(ok.Level, PermissionsFor(ok.Level, config), name, null, ok.Proof);
                    }
                    engine.Limiter.Failed(PeerId);
                    engine.Audit.Write("Mot de passe incorrect", PeerId, name);
                    engine.CodeFailed(); // un code trop essayé est abandonné
                    await RefuseAsync("Code ou mot de passe incorrect.", !last);
                    continue;

                case AuthMethod.Approval when engine.Options.Approval is not null:
                    if (await ApproveAsync(ApprovalKind.Connection, name, ct)) return new Grant(AccessLevel.Attended, config.DefaultPermissions, name, null, null);
                    break;

                default:
                    await RefuseAsync(request.Method == AuthMethod.Trusted ? "Cet appareil n'est plus autorisé." : "Réauthentification nécessaire.", !last);
                    continue;
            }
            engine.Audit.Write("Connexion refusée", PeerId, name, "refusée à l'écran");
            await RefuseAsync("La personne devant l'ordinateur a refusé la connexion.", retry: false);
            return null;
        }
        return null;
    }

    private static PasswordVerifier? Unattended(HostConfig c) => c.UnattendedEnabled ? c.UnattendedPassword : null;

    private SessionPermissions PermissionsFor(AccessLevel level, HostConfig config) =>
        level == AccessLevel.Trusted ? config.FindTrusted(PeerKey)?.Permissions ?? SessionPermissions.None : config.DefaultPermissions;

    /// <summary>Le contrôleur saisit un seul secret ; l'hôte accepte indifféremment le code de connexion ou le mot de passe permanent.</summary>
    private async Task<(AccessLevel Level, HostProof Proof)?> CheckPasswordAsync(HostConfig config, CancellationToken ct)
    {
        var binding = _mux!.Secure.ChannelBinding;
        var exchanges = new List<(AccessLevel Level, PasswordHostExchange Exchange)>();
        // Le code de connexion est déjà aléatoire : peu d'itérations suffisent.
        if (engine.AccessCode is { } code) exchanges.Add((AccessLevel.Attended, new PasswordHostExchange(PasswordVerifier.Create(code, 10_000), binding)));
        if (Unattended(config) is { } verifier) exchanges.Add((AccessLevel.Owner, new PasswordHostExchange(verifier, binding)));

        await SendAsync(MessageType.AuthChallenge, new AuthChallenge([.. exchanges.Select(e => new PasswordChallenge(e.Exchange.Salt, e.Exchange.Iterations, e.Exchange.B, e.Level == AccessLevel.Attended))]));
        var answer = await ExpectAsync<AuthProof>(MessageType.AuthProof, ct);
        for (var i = 0; i < Math.Min(answer.Proofs.Length, exchanges.Count); i++)
            if (exchanges[i].Exchange.Verify(answer.Proofs[i].A, answer.Proofs[i].Proof) is { } proof) return (exchanges[i].Level, new HostProof(i, proof));
        return null;
    }

    private async Task<bool> CheckMfaAsync(HostConfig config, HostProof? hostProof, CancellationToken ct)
    {
        if (config.TotpSecret is null) return true;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (engine.Limiter.RetryAfter("mfa:" + PeerId) > TimeSpan.Zero) break;
            await SendAsync(MessageType.AuthMfaRequired, new AuthMfaRequired(hostProof, attempt > 1));
            var answer = await ExpectAsync<AuthMfa>(MessageType.AuthMfa, ct);
            var accepted = false;
            engine.Config.Update(c =>
            {
                if (c.TotpSecret is null || Totp.Verify(c.TotpSecret, answer.Code, DateTimeOffset.UtcNow, c.LastTotpStep) is not { } step) return c;
                accepted = true;
                var updated = c with { LastTotpStep = step };
                return c.MfaRememberHours > 0 && c.FindTrusted(PeerKey) is { } d
                    ? updated.WithTrusted(d with { MfaUntil = DateTimeOffset.UtcNow.AddHours(c.MfaRememberHours) })
                    : updated;
            });
            if (accepted) { engine.Limiter.Succeeded("mfa:" + PeerId); return true; }
            engine.Limiter.Failed("mfa:" + PeerId);
            engine.Audit.Write("Second facteur incorrect", PeerId);
        }
        await RefuseAsync("Code de vérification incorrect.", retry: false);
        return false;
    }

    private async Task<bool> ApproveAsync(ApprovalKind kind, string name, CancellationToken ct)
    {
        if (engine.Options.Approval is not { } approval) return false;
        await SendAsync(MessageType.AuthWaiting, new AuthWaiting("En attente de l'accord de la personne devant l'ordinateur…"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { return await approval.AskAsync(kind, PeerId, name, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    private Task RefuseAsync(string error, bool retry, int retryAfter = 0) =>
        SendAsync(MessageType.AuthResult, new AuthResult(false, error, retry, retryAfter));

    /// <summary>Nom fourni par l'appareil distant : borné et sans caractères de contrôle avant affichage ou journalisation.</summary>
    private static string Clean(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return clean.Length == 0 ? "Appareil sans nom" : clean;
    }

    // ---------------------------------------------------------------- session

    private async Task ReceiveLoopAsync(IDesktopSession desktop, CancellationToken ct)
    {
        while (true)
        {
            InMessage? m;
            using (var silence = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                silence.CancelAfter(SilenceTimeout); // le contrôleur envoie un ping chaque seconde
                m = await _mux!.ReceiveAsync(silence.Token);
            }
            if (m is null) return;
            switch (m.Type)
            {
                case MessageType.Ping: await _mux.SendAsync(Lane.Control, MessageType.Pong, m.Body, ct); break;
                case MessageType.Goodbye: _resumable = false; return;
                case MessageType.EnrollRequest: _ = EnrollAsync(ct); break;
                default:
                    if (!PermissionGate.AllowsIncoming(m.Type, m.Body, Info!.Permissions))
                    {
                        if (m.Type == MessageType.FileRequest) await SendAsync(MessageType.FileResponse, new FileResponse(Json.Read<FileRequest>(m.Body).Id, true, "Droit non accordé par l'ordinateur distant."));
                        if (m.Type == MessageType.RenderLaunch) await SendAsync(MessageType.RenderLaunched, new RenderLaunched(Json.Read<RenderLaunch>(m.Body).Folder, false, "Le mode rendu exige les droits « clavier et souris » et « envoyer des fichiers » sur l'ordinateur distant."));
                        break;
                    }
                    LogSensitive(m);
                    await desktop.HandleAsync(m.Type, m.Body);
                    break;
            }
        }
    }

    private void LogSensitive(InMessage m)
    {
        if (m.Type == MessageType.PowerRequest) engine.Audit.Write("Action d'alimentation", PeerId, Info!.PeerName, Json.Read<PowerRequest>(m.Body).Action.ToString());
        if (m.Type == MessageType.RenderLaunch && Json.Read<RenderLaunch>(m.Body) is var launch) engine.Audit.Write("Script de rendu lancé", PeerId, Info!.PeerName, $"{RenderScripts.FileName(launch.Step)} dans {launch.Folder}");
        if (m.Type == MessageType.Unlock) engine.Audit.Write("Déverrouillage demandé", PeerId, Info!.PeerName);
        if (m.Type == MessageType.ShieldWatch) engine.Audit.Write(Json.Read<ShieldWatchRequest>(m.Body).On ? "Garde du clavier et de la souris demandée" : "Arrêt de la garde du clavier et de la souris demandé", PeerId, Info!.PeerName);
        if (m.Type == MessageType.Shield) engine.Audit.Write(Json.Read<ShieldRequest>(m.Body).On ? "Écran de verrouillage PerrScale demandé" : "Levée de l'écran de verrouillage PerrScale demandée", PeerId, Info!.PeerName);
        if (m.Type != MessageType.FileRequest) return;
        var r = Json.Read<FileRequest>(m.Body);
        var label = r.Op switch
        {
            FileOp.Download => "Fichier envoyé", FileOp.Upload => "Fichier reçu", FileOp.Delete => "Suppression", FileOp.Rename => "Renommage",
            FileOp.CreateDirectory => "Dossier créé", _ => null
        };
        if (label is not null) engine.Audit.Write(label, PeerId, Info!.PeerName, r.NewPath is null ? r.Path : $"{r.Path} → {r.NewPath}");
    }

    private ValueTask SendFromDesktopAsync(Lane lane, MessageType type, ReadOnlyMemory<byte> body) =>
        Info is { } info && PermissionGate.AllowsOutgoing(type, info.Permissions) ? _mux!.SendAsync(lane, type, body, _closing.Token) : ValueTask.CompletedTask;

    private bool CanEnroll => engine.Access is { UnattendedEnabled: true } c && c.FindTrusted(PeerKey) is null
        && (_grant!.Level == AccessLevel.Owner && c.AllowEnrollment || engine.Options.Approval is not null);

    private async Task EnrollAsync(CancellationToken ct)
    {
        try
        {
            var config = engine.Access;
            string? error = null;
            if (!config.UnattendedEnabled) error = "L'accès non assisté n'est pas activé sur cet ordinateur.";
            else if (config.FindTrusted(PeerKey) is null)
            {
                var allowed = _grant!.Level == AccessLevel.Owner && config.AllowEnrollment
                    || engine.Options.Approval is { } approval && await approval.AskAsync(ApprovalKind.Enrollment, PeerId, _grant.PeerName, ct);
                if (allowed)
                {
                    engine.Config.Update(c => c.WithTrusted(new TrustedDevice(PeerId, PeerKey, _grant.PeerName, c.DefaultPermissions, DateTimeOffset.Now) { LastSeen = DateTimeOffset.Now }));
                    engine.Audit.Write("Appareil de confiance ajouté", PeerId, _grant.PeerName);
                }
                else error = "L'enregistrement de cet appareil a été refusé.";
            }
            await SendAsync(MessageType.EnrollResult, new EnrollResult(error is null, error));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { }
    }

    private void TouchTrusted()
    {
        if (engine.Access.FindTrusted(PeerKey) is null) return;
        engine.Config.Update(c => c.FindTrusted(PeerKey) is { } d ? c.WithTrusted(d with { LastSeen = DateTimeOffset.Now }) : c);
    }

    /// <summary>Appelé à chaque changement de configuration : coupe ou restreint immédiatement les sessions concernées.</summary>
    public void ReevaluateAccess(HostConfig config)
    {
        if (Info is not { } info || _grant is not { } grant) return;
        var revoked = grant.Level == AccessLevel.Trusted && (!config.UnattendedEnabled || config.FindTrusted(PeerKey) is null)
            || grant.Level == AccessLevel.Owner && !config.UnattendedEnabled;
        if (revoked)
        {
            engine.Audit.Write("Accès révoqué", info.PeerId, info.PeerName);
            _ = CloseAsync("L'accès de cet appareil a été révoqué.", final: true);
        }
        else if (grant.Level == AccessLevel.Trusted && PermissionsFor(grant.Level, config) is var p && p != info.Permissions)
        {
            Info = info with { Permissions = p };
            engine.NotifySessions();
        }
    }

    public async Task CloseAsync(string reason, bool final)
    {
        if (final) _resumable = false;
        try { if (_mux is { } mux) await SendAsync(MessageType.Goodbye, new Goodbye(reason, final)).WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception e) when (e is IOException or TimeoutException) { }
        _closing.Cancel();
    }

    private Task SendAsync<T>(MessageType type, T body) => _mux!.SendAsync(Lane.Control, type, Json.Write(body)).AsTask();

    private async Task<T> ExpectAsync<T>(MessageType type, CancellationToken ct)
    {
        while (true)
        {
            var m = await _mux!.ReceiveAsync(ct) ?? throw new IOException("Connexion fermée pendant l'authentification.");
            if (m.Type == type) return Json.Read<T>(m.Body);
            if (m.Type == MessageType.Ping) continue;
            throw new InvalidDataException($"Message {m.Type} inattendu avant l'authentification.");
        }
    }
}
