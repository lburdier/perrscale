using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;

namespace PerrScale.Core.Files;

/// <summary>Côté contrôleur : explorateur distant et transferts dans les deux sens.</summary>
public sealed class FileClient(SendMessage send) : IDisposable
{
    private sealed class Operation
    {
        public readonly Channel<(MessageType Type, ReadOnlyMemory<byte> Body)> Inbox = Channel.CreateUnbounded<(MessageType, ReadOnlyMemory<byte>)>();
        public readonly TransferWindow Window = new();
    }

    private readonly ConcurrentDictionary<int, Operation> _operations = new();
    private int _nextId;

    public void Handle(MessageType type, ReadOnlyMemory<byte> body)
    {
        var id = type switch
        {
            MessageType.FileResponse => Json.Read<FileResponse>(body.Span).Id,
            MessageType.FileChunk => FileChunk.Read(body).Id,
            MessageType.FileAck => FileAck.Read(body.Span).Id,
            _ => 0
        };
        if (!_operations.TryGetValue(id, out var op)) return;
        if (type == MessageType.FileAck) op.Window.Acknowledge(FileAck.Read(body.Span).Received);
        else op.Inbox.Writer.TryWrite((type, body));
    }

    /// <summary>Connexion perdue : toutes les opérations en attente échouent proprement.</summary>
    public void Abort()
    {
        foreach (var op in _operations.Values) op.Inbox.Writer.TryComplete(new IOException("La connexion a été interrompue pendant l'opération."));
    }

    public void Dispose() => Abort();

    public async Task<FileResponse> ListAsync(string path, CancellationToken ct = default) => await SimpleAsync(new(0, FileOp.List, path), ct);
    public async Task CreateDirectoryAsync(string path, CancellationToken ct = default) => await SimpleAsync(new(0, FileOp.CreateDirectory, path), ct);
    public async Task DeleteAsync(string path, CancellationToken ct = default) => await SimpleAsync(new(0, FileOp.Delete, path), ct);
    public async Task RenameAsync(string path, string newPath, CancellationToken ct = default) => await SimpleAsync(new(0, FileOp.Rename, path, newPath), ct);

    private async Task<FileResponse> SimpleAsync(FileRequest request, CancellationToken ct)
    {
        var (id, op) = Begin();
        try
        {
            await send(Lane.Control, MessageType.FileRequest, Json.Write(request with { Id = id }));
            return await ResponseAsync(op, ct);
        }
        finally { _operations.TryRemove(id, out _); }
    }

    private (int, Operation) Begin()
    {
        var id = Interlocked.Increment(ref _nextId);
        var op = new Operation();
        _operations[id] = op;
        return (id, op);
    }

    private static async Task<FileResponse> ResponseAsync(Operation op, CancellationToken ct)
    {
        var (type, body) = await ReadAsync(op, ct);
        if (type != MessageType.FileResponse) throw new InvalidDataException("Réponse inattendue.");
        var response = Json.Read<FileResponse>(body.Span);
        return response.Error is null ? response : throw new IOException(response.Error);
    }

    private static async Task<(MessageType, ReadOnlyMemory<byte>)> ReadAsync(Operation op, CancellationToken ct)
    {
        try { return await op.Inbox.Reader.ReadAsync(ct); }
        catch (ChannelClosedException e) { throw e.InnerException as IOException ?? new IOException("Connexion fermée."); }
    }

    public async Task UploadAsync(string localPath, string remotePath, bool overwrite, IProgress<(long Done, long Total)>? progress = null, CancellationToken ct = default)
    {
        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var total = stream.Length;
        var (id, op) = Begin();
        var finished = false;
        try
        {
            await send(Lane.Control, MessageType.FileRequest, Json.Write(new FileRequest(id, FileOp.Upload, remotePath, Size: total, Modified: File.GetLastWriteTimeUtc(localPath), Overwrite: overwrite)));
            await ResponseAsync(op, ct);

            // Une erreur de l'hôte pendant l'envoi (disque plein…) interrompt immédiatement l'émission.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var outcome = ResponseAsync(op, ct);
            _ = outcome.ContinueWith(_ => { try { linked.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
            try
            {
                var hash = await FileServer.SendStreamAsync(send, id, stream, op.Window, done => progress?.Report((done, total)), linked.Token);
                await send(Lane.Bulk, MessageType.FileRequest, Json.Write(new FileRequest(id, FileOp.UploadEnd, Sha256: hash)));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            await outcome;
            finished = true;
        }
        finally { await EndAsync(id, finished); }
    }

    public async Task DownloadAsync(string remotePath, string localPath, bool overwrite, IProgress<(long Done, long Total)>? progress = null, CancellationToken ct = default)
    {
        if (File.Exists(localPath) && !overwrite) throw new IOException("Le fichier existe déjà.");
        var part = localPath + ".part";
        var (id, op) = Begin();
        var finished = false;
        try
        {
            await send(Lane.Control, MessageType.FileRequest, Json.Write(new FileRequest(id, FileOp.Download, remotePath)));
            var begin = await ResponseAsync(op, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
            await using (var stream = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, FileOptions.Asynchronous))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long acked = 0;
                while (true)
                {
                    var (type, body) = await ReadAsync(op, ct);
                    if (type == MessageType.FileResponse)
                    {
                        var end = Json.Read<FileResponse>(body.Span);
                        if (end.Error is not null) throw new IOException(end.Error);
                        if (end.Sha256 != Convert.ToHexString(hash.GetHashAndReset())) throw new InvalidDataException("Le fichier reçu est altéré.");
                        break;
                    }
                    var chunk = FileChunk.Read(body);
                    if (chunk.Offset != stream.Position) throw new InvalidDataException("Fichier reçu incohérent.");
                    await stream.WriteAsync(chunk.Data, ct);
                    hash.AppendData(chunk.Data.Span);
                    progress?.Report((stream.Position, Math.Max(begin.Size, stream.Position)));
                    if (stream.Position - acked >= TransferWindow.Size / 8)
                    {
                        acked = stream.Position;
                        await send(Lane.Control, MessageType.FileAck, new FileAck(id, acked).Write());
                    }
                }
            }
            File.Move(part, localPath, overwrite: true);
            if (begin.Modified is { } m) File.SetLastWriteTimeUtc(localPath, m);
            finished = true;
        }
        finally
        {
            await EndAsync(id, finished);
            if (!finished) try { File.Delete(part); } catch (IOException) { }
        }
    }

    private async Task EndAsync(int id, bool finished)
    {
        _operations.TryRemove(id, out _);
        if (finished) return;
        try { await send(Lane.Control, MessageType.FileRequest, Json.Write(new FileRequest(id, FileOp.Cancel))); }
        catch (IOException) { }
    }

    /// <summary>Nom de fichier annoncé par l'hôte, réduit à un simple nom : il ne peut pas désigner un autre dossier local.</summary>
    public static string SafeLocalName(string remoteName)
    {
        var name = remoteName.Split('/', '\\').Last();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.TrimEnd('.', ' ');
        return name.Length == 0 ? "fichier" : name;
    }
}
