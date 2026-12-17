using System.Security.Cryptography;
using System.Text.Json;

namespace PerrScale.Core.Rendering;

// Serveur de rendu : le contrôleur envoie une scène .blend à un PC, qui la calcule avec toutes ses cartes graphiques.
// Les fichiers sont désignés par leur empreinte : le PC garde ceux qu'il a déjà reçus, et seuls les nouveaux ou les
// modifiés voyagent. Pas de dépôt en ligne, pas de script à valider sur place : les images reviennent au fil du rendu.

/// <summary>Un fichier du projet. Path : relatif au dossier du projet, séparé par « \ ».</summary>
public sealed record ServeFile(string Path, long Size, string Sha256);

public enum ServeOp { Info, Submit, Start, Status, Stop }

/// <summary>Auto : toutes les cartes graphiques que Blender sait utiliser, sinon le processeur.</summary>
public enum ServeDevice { Auto, Cpu }

/// <summary>Animation : les images réglées dans la scène. Current : l'image affichée dans Blender. Range : de FirstFrame à LastFrame.</summary>
public enum ServeFrames { Animation, Current, Range }

public sealed record ServeJob(string Name, string Scene, ServeFile[] Files, ServeFrames Frames = ServeFrames.Animation, int? FirstFrame = null, int? LastFrame = null, ServeDevice Device = ServeDevice.Auto);

/// <param name="Id">Choisi par le contrôleur, renvoyé tel quel dans la réponse.</param>
/// <param name="Since">Pour Status : nombre d'images déjà connues du contrôleur.</param>
public sealed record ServeRequest(int Id, ServeOp Op, string? Job = null, ServeJob? Submit = null, int Since = 0);

public sealed record ServeGpu(string Name, long Memory);

public enum ServePhase { Starting, Rendering, Done, Failed, Stopped }

/// <summary>État écrit par le script du serveur dans « etat.json ». Devices : ce que Blender utilise réellement.</summary>
public sealed record ServeState(ServePhase Phase, string? Message = null, string[]? Devices = null, int Total = 0, string? Updated = null)
{
    public bool Finished => Phase is ServePhase.Done or ServePhase.Failed or ServePhase.Stopped;
}

public sealed record ServeFrame(string Name, long Size);

public sealed record ServeReply(int Id, ServeOp Op, string? Error = null)
{
    // Info
    public string? Blender { get; init; }
    public ServeGpu[]? Gpus { get; init; }
    // Submit
    public string? Job { get; init; }
    /// <summary>Empreintes des fichiers à envoyer, à déposer dans Inbox sous ce seul nom.</summary>
    public string[]? Missing { get; init; }
    public string? Inbox { get; init; }
    // Status
    public ServeState? State { get; init; }
    /// <summary>Images terminées, à partir de Since, dans l'ordre de leur nom.</summary>
    public ServeFrame[]? Frames { get; init; }
    /// <summary>Nombre total d'images terminées.</summary>
    public int Count { get; init; }
    /// <summary>Dossier des images sur le PC du rendu.</summary>
    public string? Output { get; init; }
}

public static class ServeRules
{
    public const int MaxFiles = 50_000, MaxFramesPerReply = 400, MaxName = 80;
    public const string OutputFolder = "rendu-perrscale";

    /// <summary>Sauvegardes de Blender, dossiers techniques et rendus déjà reçus : rien de cela ne sert au calcul.</summary>
    public static bool Skipped(string relativePath)
    {
        var parts = relativePath.Split('\\');
        if (parts[..^1].Any(p => p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.Equals("__pycache__", StringComparison.OrdinalIgnoreCase) || p.Equals(OutputFolder, StringComparison.OrdinalIgnoreCase))) return true;
        var name = parts[^1];
        if (name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".blend@", StringComparison.OrdinalIgnoreCase)) return true;
        var dot = name.LastIndexOf(".blend", StringComparison.OrdinalIgnoreCase);
        return dot > 0 && name.Length > dot + 6 && name[(dot + 6)..].All(char.IsAsciiDigit); // .blend1, .blend2…
    }

    /// <summary>Chemin relatif sans « .. », sans lecteur ni nom réservé de Windows : il ne peut pas sortir du dossier du projet.</summary>
    public static bool IsSafePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 400 || path.StartsWith('\\')) return false;
        foreach (var part in path.Split('\\'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny([.. Path.GetInvalidFileNameChars(), ':']) >= 0) return false;
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3])) return false;
        }
        return true;
    }

    public static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    /// <summary>Nom de dossier lisible tiré du nom du rendu.</summary>
    public static string FolderName(string name)
    {
        var clean = new string([.. name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : ' ')]);
        clean = string.Join('-', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? "rendu" : clean[..Math.Min(clean.Length, 40)];
    }

    /// <summary>Nom de rendu tel qu'il revient du PC : un seul segment, sans rien qui permette d'en sortir.</summary>
    public static bool IsJobName(string? job) => job is { Length: > 0 and < 80 } && job.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    /// <returns>La raison du refus, ou null.</returns>
    public static string? Check(ServeJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Name) || job.Name.Length > MaxName) return "Nom de rendu invalide.";
        if (job.Files is null || job.Files.Length == 0) return "Aucun fichier à rendre.";
        if (job.Files.Length > MaxFiles) return $"Trop de fichiers dans le projet (plus de {MaxFiles}).";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in job.Files)
        {
            if (!IsSafePath(f.Path)) return $"Chemin refusé : {f.Path}";
            if (!IsSha256(f.Sha256) || f.Size < 0) return $"Empreinte invalide : {f.Path}";
            if (!seen.Add(f.Path)) return $"Fichier en double : {f.Path}";
        }
        if (!job.Scene.EndsWith(".blend", StringComparison.OrdinalIgnoreCase) || !seen.Contains(job.Scene)) return "La scène .blend ne fait pas partie des fichiers envoyés.";
        if (job.Frames == ServeFrames.Range && (job.FirstFrame is not { } first || job.LastFrame is not { } last || first > last || first < -1_048_574 || last > 1_048_574))
            return "Plage d'images invalide.";
        return null;
    }
}

/// <summary>Liste et empreintes des fichiers d'un projet, calculées sur l'ordinateur qui envoie.</summary>
public static class ServeManifest
{
    private sealed record Known(long Size, long Written, string Sha256);

    /// <param name="only">Chemins relatifs à garder ; null : tout le dossier.</param>
    /// <param name="hashCache">Fichier où retenir les empreintes : un fichier inchangé n'est pas relu au rendu suivant.</param>
    public static ServeFile[] Build(string root, IReadOnlyCollection<string>? only, string? hashCache, IProgress<(long Done, long Total)>? progress = null, CancellationToken ct = default)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        var files = only is not null
            ? only.Select(p => new FileInfo(Path.Combine(root, p))).ToList()
            : new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint })
                .Where(f => !ServeRules.Skipped(f.FullName[(root.Length + 1)..])).ToList();
        if (files.Count > ServeRules.MaxFiles) throw new IOException($"Le dossier contient plus de {ServeRules.MaxFiles} fichiers : choisissez un dossier de projet plus précis.");

        var known = Load(hashCache);
        var total = files.Sum(f => f.Length);
        long done = 0;
        var result = new List<ServeFile>(files.Count);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = file.FullName[(root.Length + 1)..];
            if (!ServeRules.IsSafePath(relative)) throw new IOException($"Nom de fichier impossible à envoyer : {relative}");
            var written = file.LastWriteTimeUtc.Ticks;
            if (!known.TryGetValue(file.FullName, out var k) || k.Size != file.Length || k.Written != written)
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
                var start = done;
                var hash = HashWithProgress(stream, n => progress?.Report((start + n, total)), ct);
                known[file.FullName] = k = new Known(file.Length, written, hash);
            }
            done += file.Length;
            progress?.Report((done, total));
            result.Add(new ServeFile(relative, k.Size, k.Sha256));
        }
        Save(hashCache, known);
        return [.. result];
    }

    private static string HashWithProgress(Stream stream, Action<long> report, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long read = 0;
        for (int n; (n = stream.Read(buffer)) > 0;)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, n);
            report(read += n);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();

    private static Dictionary<string, Known> Load(string? path)
    {
        try { if (path is not null && File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<string, Known>>(File.ReadAllBytes(path)) is { } d ? new(d, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static void Save(string? path, Dictionary<string, Known> known)
    {
        if (path is null) return;
        // On ne garde que les fichiers encore présents, pour que la liste ne grossisse pas indéfiniment.
        var kept = known.Where(k => File.Exists(k.Key)).Take(200_000).ToDictionary();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(kept));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
