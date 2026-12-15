using System.Text.Json.Serialization;

namespace PerrScale.Core.Rendering;

public enum RenderTool { Blender, Command }

public enum RenderTransfer
{
    /// <summary>Dépôt et lien SwissTransfer.</summary>
    SwissTransfer,
    /// <summary>Par la connexion PerrScale, chiffrée de bout en bout et sans limite de taille.</summary>
    Direct
}

/// <summary>Ce que l'utilisateur demande depuis la fenêtre « rendu ».</summary>
public sealed record RenderSettings
{
    public required string Name { get; init; }

    /// <summary>Dossier du projet ou fichier seul sur cet ordinateur. Null si un lien existant est fourni.</summary>
    public string? Source { get; init; }
    public RenderTransfer ProjectTransfer { get; init; }
    public RenderTransfer ResultTransfer { get; init; }
    public string? ExistingLink { get; init; }
    public string? ExistingLinkPassword { get; init; }

    public RenderTool Tool { get; init; }
    /// <summary>Scène .blend, relative au dossier du projet. Null : la première trouvée.</summary>
    public string? Scene { get; init; }
    public int? FirstFrame { get; init; }
    public int? LastFrame { get; init; }
    public string? Format { get; init; }
    public string? CyclesDevice { get; init; }
    /// <summary>Chemin de blender.exe sur le PC distant. Null : recherche automatique, versions portables d'abord.</summary>
    public string? BlenderPath { get; init; }
    /// <summary>Dossier ou .zip d'un logiciel portable de cet ordinateur, à envoyer avec le projet.</summary>
    public string? PortableSoftware { get; init; }
    public string? Command { get; init; }

    /// <summary>Faux : le PC distant propose de lancer le rendu et attend un accord.</summary>
    public bool AutoStart { get; init; }
    public string? ResultPassword { get; init; }
    public int ValidityDays { get; init; } = 7;

    public int ExpectedFrames => Tool == RenderTool.Blender && (FirstFrame, LastFrame) is ({ } a, { } b) ? Math.Max(1, b - a + 1) : 0;
}

/// <summary>Scripts pouvant être lancés à distance. Rien d'autre ne peut l'être par ce biais.</summary>
public enum RenderStep { Fetch, Render, Deposit }

public enum RenderPhase { Preparing, Download, Organize, Ready, Render, Deposit, AwaitingToken, Done, Failed, Canceled }

/// <summary>État écrit par le script du PC distant dans « etat.json ».</summary>
public sealed record RenderStatus(RenderPhase Phase, string? Message = null, long Done = 0, long Total = 0, string? Link = null, string? Result = null, long ResultSize = 0, string? ResultSha256 = null, string? Updated = null)
{
    [JsonIgnore] public bool Finished => Phase is RenderPhase.Done or RenderPhase.Failed or RenderPhase.Canceled;
}

/// <summary>Contenu de « travail.json », lu par le script du PC distant.</summary>
public sealed record RenderJobFile(string Name, string Api, string? Link, string? LinkPassword, string? PackageSha256, bool AutoStart, RenderTransfer ResultTransfer, string? ResultPassword, int ValidityDays, long? Account, int ExpectedFrames);

/// <summary>Rendu suivi par le contrôleur, conservé d'une session à l'autre.</summary>
public sealed record RenderJob(Guid Id, string ComputerId, string ComputerName, string Name, DateTimeOffset Created)
{
    /// <summary>Dossier du rendu sur le PC distant ; null tant que l'envoi n'est pas terminé.</summary>
    public string? Folder { get; init; }
    public RenderTransfer ResultTransfer { get; init; }
    public string? ResultPassword { get; init; }
    public RenderStatus Status { get; init; } = new(RenderPhase.Preparing, "Préparation du projet");
}

/// <param name="Token">Jeton SwissTransfer, transmis par la session chiffrée et gardé en mémoire par le script, jamais écrit sur le disque.</param>
public sealed record RenderLaunch(string Folder, RenderStep Step, string? Token = null);
public sealed record RenderLaunched(string Folder, bool Ok, string? Error = null);
