using System.IO.Compression;
using System.Security.Cryptography;

namespace PerrScale.Core.Rendering;

/// <summary>Réunit le projet (et le logiciel portable éventuel) dans un seul .zip, vérifié à l'arrivée par son empreinte.</summary>
public static class RenderPackage
{
    private static readonly HashSet<string> Compressed = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".7z", ".rar", ".jpg", ".jpeg", ".png", ".exr", ".webp", ".mp4", ".mov", ".mkv", ".mp3", ".ogg", ".flac", ".gz", ".zst" };

    private static readonly EnumerationOptions Walk = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>Scènes .blend d'un projet, relatives à son dossier, les moins enfouies d'abord.</summary>
    public static string[] Scenes(string source) => Directory.Exists(source)
        ? [.. Directory.EnumerateFiles(source, "*.blend", Walk).Take(500).Select(f => Path.GetRelativePath(source, f)).OrderBy(f => f.Count(c => c == '\\')).ThenBy(f => f, StringComparer.CurrentCultureIgnoreCase)]
        : source.EndsWith(".blend", StringComparison.OrdinalIgnoreCase) ? [Path.GetFileName(source)] : [];

    /// <returns>Empreinte SHA-256 du paquet.</returns>
    public static async Task<string> CreateAsync(string source, string? software, string destination, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        var entries = new List<(string File, string Name)>();
        Add(source, "projet", asProject: true);
        if (software is not null) Add(software, "logiciels", asProject: false);
        if (entries.Count == 0) throw new IOException("Le projet ne contient aucun fichier.");

        var total = entries.Sum(e => new FileInfo(e.File).Length);
        long done = 0;
        await using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            var buffer = new byte[1 << 20];
            foreach (var (file, name) in entries)
            {
                var entry = zip.CreateEntry(name, Compressed.Contains(Path.GetExtension(file)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                var modified = File.GetLastWriteTime(file);
                if (modified.Year is >= 1980 and <= 2107) entry.LastWriteTime = modified;
                await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var target = entry.Open();
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report((done += read, total));
                }
            }
        }
        await using var packed = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(packed, ct));

        void Add(string path, string folder, bool asProject)
        {
            if (File.Exists(path)) { entries.Add((path, $"{folder}/{Path.GetFileName(path)}")); return; }
            if (!Directory.Exists(path)) throw new IOException($"Introuvable : {path}");
            var prefix = asProject ? folder : $"{folder}/{new DirectoryInfo(path).Name}";
            foreach (var file in Directory.EnumerateFiles(path, "*", Walk))
                if (!asProject || !IsBackup(file)) entries.Add((file, $"{prefix}/{Path.GetRelativePath(path, file).Replace('\\', '/')}"));
        }
    }

    /// <summary>Sauvegardes automatiques de Blender (.blend1, .blend2…) : lourdes et inutiles au rendu.</summary>
    private static bool IsBackup(string file) =>
        Path.GetExtension(file) is var e && e.StartsWith(".blend", StringComparison.OrdinalIgnoreCase) && e.Length > 6 && e.AsSpan(6).IndexOfAnyExceptInRange('0', '9') < 0;
}
