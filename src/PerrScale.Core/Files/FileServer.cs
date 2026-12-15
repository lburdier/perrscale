using System.Collections.Concurrent;
using System.Security.Cryptography;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;

namespace PerrScale.Core.Files;

public delegate ValueTask SendMessage(Lane lane, MessageType type, ReadOnlyMemory<byte> body);

/// <summary>Sous quel compte Windows les fichiers sont ouverts. En mode service : celui de l'utilisateur connecté, jamais SYSTEM.</summary>
public interface IFileAccess
{
    T Run<T>(Func<T> action);

    /// <summary>Raccourcis proposés à la racine de l'explorateur.</summary>
    IEnumerable<(string Label, string Path)> KnownFolders() =>
    [
        ("Bureau", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
        ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
        ("Dossier personnel", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
    ];
}

public sealed class CurrentUserFileAccess : IFileAccess
{
    public T Run<T>(Func<T> action) => action();
}

/// <summary>Limite la quantité de données « en vol » pour qu'un gros fichier n'occupe pas toute la mémoire.</summary>
public sealed class TransferWindow
{
    public const int Size = 4 * 1024 * 1024;
    private readonly SemaphoreSlim _signal = new(0);
    private long _acked;

    public void Acknowledge(long received)
    {
        if (received <= Interlocked.Read(ref _acked)) return;
        Interlocked.Exchange(ref _acked, received);
        _signal.Release();
    }

    public async Task WaitAsync(long sent, CancellationToken ct)
    {
        while (sent - Interlocked.Read(ref _acked) >= Size) await _signal.WaitAsync(ct);
    }
}

/// <summary>Côté hôte : exploration, envoi et réception de fichiers.</summary>
public sealed class FileServer(SendMessage send, IFileAccess access) : IDisposable
{
    public const int ChunkSize = 64 * 1024;
    private const int MaxTransfers = 8;

    private sealed class Upload(FileStream stream, string finalPath, string partPath, long size, DateTime? modified) : IDisposable
    {
        public readonly FileStream Stream = stream;
        public readonly string FinalPath = finalPath, PartPath = partPath;
        public readonly long Size = size;
        public readonly DateTime? Modified = modified;
        public readonly IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long LastAck;
        public void Dispose() { Stream.Dispose(); Hash.Dispose(); }
    }

    private sealed record Download(TransferWindow Window, CancellationTokenSource Cancel);

    private readonly ConcurrentDictionary<int, Upload> _uploads = new();
    private readonly ConcurrentDictionary<int, Download> _downloads = new();

    public async ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body)
    {
        switch (type)
        {
            case MessageType.FileRequest: await HandleRequestAsync(Json.Read<FileRequest>(body.Span)); break;
            case MessageType.FileChunk: await HandleChunkAsync(FileChunk.Read(body)); break;
            case MessageType.FileAck:
                var ack = FileAck.Read(body.Span);
                if (_downloads.TryGetValue(ack.Id, out var d)) d.Window.Acknowledge(ack.Received);
                break;
        }
    }

    private async Task HandleRequestAsync(FileRequest r)
    {
        try
        {
            switch (r.Op)
            {
                case FileOp.List: await RespondAsync(access.Run(() => List(r))); break;
                case FileOp.CreateDirectory: access.Run(() => Directory.CreateDirectory(Full(r.Path))); await RespondAsync(new(r.Id, true)); break;
                case FileOp.Delete: access.Run(() => Delete(Full(r.Path))); await RespondAsync(new(r.Id, true)); break;
                case FileOp.Rename: access.Run(() => Rename(Full(r.Path), Full(r.NewPath))); await RespondAsync(new(r.Id, true)); break;
                case FileOp.Download: StartDownload(r); break;
                case FileOp.Upload: await StartUploadAsync(r); break;
                case FileOp.UploadEnd: await FinishUploadAsync(r); break;
                case FileOp.Cancel: Cancel(r.Id); break;
            }
        }
        catch (Exception e) when (IsFileError(e)) { await RespondAsync(new(r.Id, true, e.Message)); }
    }

    public static bool IsFileError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException or System.Security.SecurityException or InvalidOperationException;

    private ValueTask RespondAsync(FileResponse r, Lane lane = Lane.Control) => send(lane, MessageType.FileResponse, Json.Write(r));

    private static string Full(string? path) =>
        string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ? throw new ArgumentException("Chemin complet attendu.") : Path.GetFullPath(path);

    private FileResponse List(FileRequest r)
    {
        if (string.IsNullOrEmpty(r.Path))
        {
            var roots = new List<FileEntry>();
            foreach (var (label, folder) in access.KnownFolders())
                if (folder.Length > 0 && Directory.Exists(folder)) roots.Add(new FileEntry(label, folder, true, 0, DateTime.MinValue));
            foreach (var drive in DriveInfo.GetDrives())
                if (drive.IsReady) roots.Add(new FileEntry($"{drive.Name} {drive.VolumeLabel}".Trim(), drive.Name, true, drive.TotalSize, DateTime.MinValue));
            return new(r.Id, true, Path: "", Entries: [.. roots]);
        }

        var directory = new DirectoryInfo(Full(r.Path));
        var entries = directory.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Take(20_000)
            .Select(i => new FileEntry(i.Name, i.FullName, i is DirectoryInfo, i is FileInfo f ? f.Length : 0, i.LastWriteTimeUtc))
            .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return new(r.Id, true, Path: directory.FullName, Parent: directory.Parent?.FullName ?? "", Entries: entries);
    }

    private static bool Delete(string path)
    {
        if (Path.GetPathRoot(path) == path) throw new InvalidOperationException("Suppression d'un lecteur refusée.");
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
        else throw new FileNotFoundException("Élément introuvable.");
        return true;
    }

    private static bool Rename(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        return true;
    }

    // ---------------------------------------------------------------- hôte → contrôleur

    private void StartDownload(FileRequest r)
    {
        if (_downloads.Count >= MaxTransfers) throw new InvalidOperationException("Trop de transferts simultanés.");
        // Ouvert sous l'identité voulue ; la lecture du descripteur ne dépend ensuite plus du compte.
        var stream = access.Run(() => new FileStream(Full(r.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan));
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        var download = new Download(new TransferWindow(), new CancellationTokenSource());
        if (!_downloads.TryAdd(r.Id, download)) { stream.Dispose(); throw new InvalidOperationException("Transfert déjà en cours."); }
        _ = Task.Run(async () =>
        {
            try
            {
                await using (stream)
                {
                    await RespondAsync(new(r.Id, false, Size: stream.Length, Modified: modified), Lane.Bulk);
                    var hash = await SendStreamAsync(send, r.Id, stream, download.Window, null, download.Cancel.Token);
                    await RespondAsync(new(r.Id, true, Sha256: hash), Lane.Bulk);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (IsFileError(e))
            {
                try { await RespondAsync(new(r.Id, true, e.Message), Lane.Bulk); } catch (IOException) { }
            }
            finally { _downloads.TryRemove(r.Id, out _); }
        });
    }

    /// <summary>Boucle d'émission commune à l'hôte (téléchargement) et au contrôleur (envoi).</summary>
    public static async Task<string> SendStreamAsync(SendMessage send, int id, Stream stream, TransferWindow window, Action<long>? progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSize];
        long offset = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            await window.WaitAsync(offset, ct);
            hash.AppendData(buffer, 0, read);
            await send(Lane.Bulk, MessageType.FileChunk, new FileChunk(id, offset, buffer.AsMemory(0, read)).Write());
            offset += read;
            progress?.Invoke(offset);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // ---------------------------------------------------------------- contrôleur → hôte

    private async Task StartUploadAsync(FileRequest r)
    {
        if (_uploads.Count >= MaxTransfers) throw new InvalidOperationException("Trop de transferts simultanés.");
        var upload = access.Run(() =>
        {
            var final = Full(r.Path);
            if (File.Exists(final) && !r.Overwrite) throw new IOException("Le fichier existe déjà.");
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            var part = final + $".{r.Id}.part";
            return new Upload(new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, FileOptions.Asynchronous), final, part, r.Size, r.Modified);
        });
        if (!_uploads.TryAdd(r.Id, upload)) { upload.Dispose(); throw new InvalidOperationException("Transfert déjà en cours."); }
        await RespondAsync(new(r.Id, false));
    }

    private async Task HandleChunkAsync(FileChunk c)
    {
        if (!_uploads.TryGetValue(c.Id, out var u)) return; // transfert annulé : morceaux encore en route
        try
        {
            if (c.Offset != u.Stream.Position || u.Stream.Position + c.Data.Length > u.Size) throw new InvalidDataException("Fichier reçu incohérent.");
            await u.Stream.WriteAsync(c.Data);
            u.Hash.AppendData(c.Data.Span);
            if (u.Stream.Position - u.LastAck >= TransferWindow.Size / 8)
            {
                u.LastAck = u.Stream.Position;
                await send(Lane.Control, MessageType.FileAck, new FileAck(c.Id, u.LastAck).Write());
            }
        }
        catch (Exception e) when (IsFileError(e))
        {
            Cancel(c.Id);
            await RespondAsync(new(c.Id, true, e.Message));
        }
    }

    private async Task FinishUploadAsync(FileRequest r)
    {
        if (!_uploads.TryRemove(r.Id, out var u)) return;
        var complete = false;
        try
        {
            var hash = Convert.ToHexString(u.Hash.GetHashAndReset());
            if (u.Stream.Position != u.Size || hash != r.Sha256) throw new InvalidDataException("Le fichier reçu est incomplet ou altéré.");
            await u.Stream.FlushAsync();
            u.Dispose();
            access.Run(() =>
            {
                File.Move(u.PartPath, u.FinalPath, overwrite: true);
                if (u.Modified is { } m) File.SetLastWriteTimeUtc(u.FinalPath, m);
                return true;
            });
            complete = true;
            await RespondAsync(new(r.Id, true, Sha256: hash));
        }
        finally { if (!complete) Discard(u); }
    }

    private void Cancel(int id)
    {
        if (_downloads.TryRemove(id, out var d)) d.Cancel.Cancel();
        if (_uploads.TryRemove(id, out var u)) Discard(u);
    }

    private void Discard(Upload u)
    {
        u.Dispose();
        try { access.Run(() => { File.Delete(u.PartPath); return true; }); }
        catch (Exception e) when (IsFileError(e)) { }
    }

    public void Dispose()
    {
        foreach (var id in _downloads.Keys.Concat(_uploads.Keys).ToArray()) Cancel(id);
    }
}
