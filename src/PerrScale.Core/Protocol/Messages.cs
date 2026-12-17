using System.Text.Json;
using System.Text.Json.Serialization;
using PerrScale.Core.Security;

namespace PerrScale.Core.Protocol;

public enum MessageType : ushort
{
    // Authentification et vie de la session
    AuthOffer = 1, AuthRequest, AuthChallenge, AuthProof, AuthMfaRequired, AuthMfa, AuthWaiting, AuthResult,
    EnrollRequest, EnrollResult, Goodbye, Ping, Pong,

    // Bureau : hôte → contrôleur
    ScreenInfo = 20, DesktopState, VideoFrame, CursorShape, CursorPosition,

    // Bureau : contrôleur → hôte
    ViewSettings = 30, FrameAck, Mouse, Key, ReleaseKeys, TypeText,

    Clipboard = 40,

    PowerRequest = 50, PowerResult, Unlock, UnlockFailed, Shield, ShieldResult, ShieldWatch,

    FileRequest = 60, FileResponse, FileChunk, FileAck,

    RenderLaunch = 70, RenderLaunched,

    HealthRequest = 80, HealthReport, PerfRequest, PerfReport, ActivityRequest, ActivityReport, ScreenPowerRequest, ScreenPowerReport, ScreenPowerSet, ScreenPowerSetResult,

    /// <summary>Serveur de rendu : ServeRequest et ServeReply, en JSON.</summary>
    RenderServe = 90, RenderServed
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static byte[] Write<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Read<T>(ReadOnlySpan<byte> body)
    {
        try { return JsonSerializer.Deserialize<T>(body, Options) ?? throw new InvalidDataException("Message JSON vide."); }
        catch (JsonException e) { throw new InvalidDataException("Message JSON invalide.", e); }
    }
}

// ---------------------------------------------------------------- authentification

/// <summary>Ce que l'hôte accepte, sans rien révéler de lui avant l'authentification.</summary>
public sealed record AuthOffer(bool Trusted, bool Password, bool Approval);

public enum AuthMethod { Trusted, Ticket, Password, Approval }

public sealed record AuthRequest(AuthMethod Method, string ClientName, byte[]? Ticket = null);

/// <param name="TemporaryCode">Vrai pour le code affiché à l'écran, dont la saisie tolère minuscules et espaces.</param>
public sealed record PasswordChallenge(byte[] Salt, int Iterations, byte[] B, bool TemporaryCode);
public sealed record AuthChallenge(PasswordChallenge[] Challenges);
public sealed record PasswordProof(byte[] A, byte[] Proof);
public sealed record AuthProof(PasswordProof[] Proofs);

/// <summary>Preuve que l'hôte connaît aussi le mot de passe : protège contre un hôte usurpé.</summary>
public sealed record HostProof(int Index, byte[] Proof);

public sealed record AuthMfaRequired(HostProof? HostProof, bool PreviousCodeRejected);
public sealed record AuthMfa(string Code);
public sealed record AuthWaiting(string Reason);

/// <param name="OneTime">Cet identifiant n'accepte que des codes : inutile de le garder dans la liste des ordinateurs.</param>
public sealed record HostInfo(string Name, string OperatingSystem, string Version, bool ServiceMode, string[] MacAddresses, string[] Broadcasts, bool OneTime = false);

public sealed record AuthResult(
    bool Ok,
    string? Error = null,
    bool CanRetry = false,
    int RetryAfterSeconds = 0,
    HostProof? HostProof = null,
    byte[]? Ticket = null,
    SessionPermissions Permissions = SessionPermissions.None,
    HostInfo? Host = null,
    bool DeviceTrusted = false,
    bool CanEnroll = false);

public sealed record EnrollResult(bool Ok, string? Error = null);

/// <param name="Final">Vrai si le contrôleur ne doit pas tenter de se reconnecter (révocation, déconnexion voulue).</param>
public sealed record Goodbye(string Reason, bool Final);

// ---------------------------------------------------------------- bureau

/// <param name="Name">Nom du périphérique Windows (« \\.\DISPLAY1 »), qui sert à la capture.</param>
public sealed record MonitorInfo(int Id, string Name, int X, int Y, int Width, int Height, bool Primary)
{
    /// <summary>Nom commercial de l'écran. Absent si Windows l'ignore, ou si l'hôte est en version 1.0.1 ou antérieure.</summary>
    public string? Label { get; init; }
}

public sealed record ScreenInfo(MonitorInfo[] Monitors, int Current)
{
    private const int MaxTitle = 40;

    /// <summary>Un titre à afficher par écran, dans le même ordre. Deux écrans du même modèle sont numérotés.</summary>
    public string[] Titles()
    {
        // Ces noms viennent de l'autre ordinateur : une seule ligne, de longueur bornée.
        var names = Monitors.Select(m => new string((m.Label ?? "").Where(c => !char.IsControl(c)).Take(MaxTitle).ToArray()).Trim()).ToArray();
        return [.. names.Select((name, i) =>
            name.Length == 0 ? $"écran {i + 1}"
            : names.Count(n => n == name) > 1 ? $"{name} ({names.Take(i + 1).Count(n => n == name)})"
            : name)];
    }
}

public enum DesktopStatus { Normal, Locked, SecureUnavailable, Switching }
/// <param name="CanUnlock">Vrai sur l'écran de connexion Windows lui-même (pas sur une demande UAC), quand l'hôte sait y saisir un mot de passe.</param>
public sealed record DesktopState(DesktopStatus Status, string? Message = null, bool CanUnlock = false)
{
    /// <summary>L'hôte sait afficher l'écran de verrouillage PerrScale. Absent des versions 1.0.5 et antérieures.</summary>
    public bool CanShield { get; init; }
    /// <summary>L'écran de verrouillage PerrScale est affiché : la session reste ouverte, mais personne sur place ne peut s'en servir.</summary>
    public bool Shielded { get; init; }
    /// <summary>La garde est active : le premier contact avec le clavier ou la souris physiques affiche l'écran de verrouillage.</summary>
    public bool ShieldWatching { get; init; }
}

public enum QualityMode { Auto, Sharp, Fast }

/// <param name="MonitorId">-1 : tous les écrans ; null : écran principal.</param>
public sealed record ViewSettings(int? MonitorId, QualityMode Quality, int MaxFps);

public enum PowerAction { Lock, SecureAttention, Sleep, Restart, Shutdown, SignOut }
public sealed record PowerRequest(PowerAction Action);
public sealed record PowerResult(PowerAction Action, bool Ok, string? Error = null);

/// <param name="Secret">Mot de passe ou code PIN Windows, que l'hôte saisit sur l'écran de connexion. Jamais conservé ni journalisé par l'hôte.</param>
public sealed record UnlockRequest(string Secret);
/// <summary>La réussite, elle, se voit au retour du bureau (<see cref="DesktopStatus.Normal"/>).</summary>
public sealed record UnlockFailed(string Error);

/// <summary>Affiche ou lève l'écran de verrouillage PerrScale, qui protège la session ouverte sans la fermer.</summary>
/// <summary>Allume ou éteint un moniteur par son câble (DDC/CI). Name : nom Windows de l'écran, null pour tous.</summary>
public sealed record ScreenPowerCommand(string? Name, bool On);
/// <param name="Error">Null si chaque moniteur visé a accepté la commande.</param>
public sealed record ScreenPowerCommandResult(string? Name, bool On, string? Error);

public sealed record ShieldRequest(bool On)
{
    /// <summary>Apparence de l'écran. Ignorée par les hôtes 1.0.7 et antérieurs, qui affichent toujours le verrouillage.</summary>
    public ShieldStyle Style { get; init; }
}

public enum ShieldStyle
{
    /// <summary>Celle choisie sur l'ordinateur verrouillé.</summary>
    Default,
    Lock,
    /// <summary>Un écran de mise à jour de Windows ; un clic ou une touche fait apparaître le verrouillage.</summary>
    Update
}
/// <summary>Active ou arrête la garde. Réponse par <see cref="ShieldResult"/> seulement en cas de refus.</summary>
public sealed record ShieldWatchRequest(bool On);
public sealed record ShieldResult(bool On, bool Ok, string? Error = null);

// ---------------------------------------------------------------- fichiers

public enum FileOp { List, CreateDirectory, Delete, Rename, Download, Upload, UploadEnd, Cancel }

public sealed record FileRequest(int Id, FileOp Op, string? Path = null, string? NewPath = null, long Size = 0, DateTime? Modified = null, string? Sha256 = null, bool Overwrite = false);

public sealed record FileEntry(string Name, string Path, bool IsDirectory, long Size, DateTime Modified);

public sealed record FileResponse(int Id, bool Done, string? Error = null, string? Path = null, string? Parent = null, FileEntry[]? Entries = null, long Size = 0, DateTime? Modified = null, string? Sha256 = null);
