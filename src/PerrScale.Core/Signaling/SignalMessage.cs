using System.Security.Cryptography;
using System.Text;

namespace PerrScale.Core.Signaling;

/// <summary>État d'un ordinateur vu du tableau de bord.</summary>
public enum PresenceState { Offline, Online, Locked, Sleeping }

/// <summary>Protections PerrScale actives sur un ordinateur, vues seulement de ses appareils de confiance.</summary>
[Flags]
public enum PresenceGuard
{
    None = 0,
    /// <summary>La garde affichera l'écran de verrouillage au premier contact avec le clavier ou la souris.</summary>
    Watching = 1,
    /// <summary>L'écran de verrouillage PerrScale est affiché.</summary>
    Shielded = 2
}

public enum SignalType
{
    Challenge, Register, Registered, Rejected,
    State, Watch, Presence,
    Connect, Incoming, Accept, Refuse, Accepted, Failed,
    Wake, Ping, Pong,
    Resolve, Resolved, CodeTaken
}

/// <summary>Message JSON échangé avec le serveur de signalisation. Seuls les champs utiles au type sont renseignés.</summary>
public sealed record SignalMessage(SignalType Type)
{
    // Enregistrement
    public byte[]? Nonce { get; init; }
    public byte[]? PublicKey { get; init; }
    public byte[]? Signature { get; init; }
    public byte[]? AccessProof { get; init; }
    public bool? AcceptsConnections { get; init; }
    public int? StunPort { get; init; }
    public string[]? StunServers { get; init; }
    /// <summary>Annoncé par les serveurs qui savent retrouver un ordinateur par son code (1.0.4 et suivants).</summary>
    public bool? Codes { get; init; }

    // Présence
    public PresenceState? State { get; init; }
    /// <summary>Absent des versions 1.0.7 et antérieures, du client comme du serveur.</summary>
    public PresenceGuard? Guard { get; init; }
    public string[]? Watchers { get; init; }
    public string[]? Ids { get; init; }
    /// <summary>Première moitié du code de connexion affiché par l'hôte. Absent : aucun code en cours.</summary>
    public string? Code { get; init; }

    // Mise en relation
    public string? Id { get; init; }
    public string? Request { get; init; }
    public string? Session { get; init; }
    public string? Connection { get; init; }
    public string[]? Candidates { get; init; }
    public string? RelayUrl { get; init; }
    public string? RelayToken { get; init; }
    public string? Error { get; init; }

    // Réveil par le réseau
    public string[]? MacAddresses { get; init; }
    public long? Time { get; init; }
}

/// <summary>Données signées ou authentifiées, partagées entre clients et serveur.</summary>
public static class SignalProof
{
    public static byte[] Register(byte[] nonce) => [.. Encoding.ASCII.GetBytes("PerrScale register v1\0"), .. nonce];

    public static byte[] Access(string accessKey, byte[] nonce) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(accessKey), nonce);

    public static byte[] Wake(string relayDevice, string[] macs, long time) =>
        Encoding.UTF8.GetBytes($"PerrScale wake v1\0{relayDevice}\0{string.Join(',', macs)}\0{time}");
}
