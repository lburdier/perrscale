using System.Buffers.Binary;
using System.Threading.Channels;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;

namespace PerrScale.Core.Transport;

public enum Lane : byte { Control = 0, Video = 1, Bulk = 2 }

public sealed record InMessage(MessageType Type, byte[] Body);

/// <summary>
/// Partage un canal chiffré entre trois voies. Les messages sont découpés en morceaux de 16 Kio : un clic de souris
/// n'attend jamais la fin d'un transfert de fichier ou d'une image.
/// </summary>
public sealed class MuxConnection : IAsyncDisposable
{
    private const int ChunkSize = 16 * 1024;
    private const int MaxMessage = 48 * 1024 * 1024;

    private sealed class Pending(MessageType type, ReadOnlyMemory<byte> body)
    {
        public readonly MessageType Type = type;
        public readonly ReadOnlyMemory<byte> Body = body;
        public int Offset;
    }

    private readonly SecureChannel _channel;
    private readonly Channel<Pending>[] _lanes =
    [
        System.Threading.Channels.Channel.CreateBounded<Pending>(4096),
        System.Threading.Channels.Channel.CreateBounded<Pending>(4),
        System.Threading.Channels.Channel.CreateBounded<Pending>(4)
    ];
    private readonly SemaphoreSlim _work = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly MemoryStream?[] _assembling = new MemoryStream?[3];
    private readonly Task _sendLoop;
    private long _bytesSent, _bytesReceived;
    private volatile bool _closing;
    private int _disposed;

    public MuxConnection(SecureChannel channel)
    {
        _channel = channel;
        _sendLoop = Task.Run(SendLoopAsync);
    }

    public SecureChannel Secure => _channel;
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    public async ValueTask SendAsync(Lane lane, MessageType type, ReadOnlyMemory<byte> body, CancellationToken ct = default)
    {
        try
        {
            await _lanes[(int)lane].Writer.WriteAsync(new Pending(type, body), ct);
            _work.Release();
        }
        catch (ChannelClosedException) { throw new IOException("Session fermée."); }
    }

    /// <summary>Attend le prochain message complet ; null quand la connexion est terminée.</summary>
    public async ValueTask<InMessage?> ReceiveAsync(CancellationToken ct)
    {
        while (true)
        {
            var chunk = await _channel.ReceiveAsync(ct);
            if (chunk is null) return null;
            Interlocked.Add(ref _bytesReceived, chunk.Length);
            if (chunk.Length < 1) throw new InvalidDataException("Morceau vide.");
            var lane = chunk[0] & 0x03;
            var last = (chunk[0] & 0x80) != 0;
            if (lane > 2) throw new InvalidDataException("Voie inconnue.");

            if (last && _assembling[lane] is null) return Parse(chunk.AsSpan(1));
            var buffer = _assembling[lane] ??= new MemoryStream();
            if (buffer.Length + chunk.Length > MaxMessage) throw new InvalidDataException("Message trop grand.");
            buffer.Write(chunk, 1, chunk.Length - 1);
            if (!last) continue;
            _assembling[lane] = null;
            return Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
    }

    private static InMessage Parse(ReadOnlySpan<byte> m)
    {
        if (m.Length < 2) throw new InvalidDataException("Message tronqué.");
        return new InMessage((MessageType)BinaryPrimitives.ReadUInt16LittleEndian(m), m[2..].ToArray());
    }

    private async Task SendLoopAsync()
    {
        var current = new Pending?[3];
        var videoStreak = 0;
        try
        {
            while (true)
            {
                for (var i = 0; i < 3; i++)
                    if (current[i] is null && _lanes[i].Reader.TryRead(out var next)) current[i] = next;

                // Contrôle d'abord ; puis 4 morceaux vidéo pour 1 morceau de fichier afin que les transferts avancent toujours.
                int lane;
                if (current[0] is not null) lane = 0;
                else if (current[1] is not null && (videoStreak < 4 || current[2] is null)) { lane = 1; videoStreak++; }
                else if (current[2] is not null) { lane = 2; videoStreak = 0; }
                else if (_closing) return;
                else { await _work.WaitAsync(_cts.Token); continue; }

                var m = current[lane]!;
                var header = m.Offset == 0 ? 3 : 1;
                var size = Math.Min(ChunkSize - header, m.Body.Length - m.Offset);
                var last = m.Offset + size == m.Body.Length;
                var chunk = new byte[header + size];
                chunk[0] = (byte)(lane | (last ? 0x80 : 0));
                if (m.Offset == 0) BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(1), (ushort)m.Type);
                m.Body.Span.Slice(m.Offset, size).CopyTo(chunk.AsSpan(header));
                m.Offset += size;
                if (last) current[lane] = null;
                await _channel.SendAsync(chunk, _cts.Token);
                Interlocked.Add(ref _bytesSent, chunk.Length);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally { foreach (var l in _lanes) l.Writer.TryComplete(); }
    }

    /// <summary>Ferme après avoir laissé partir les messages en attente (motif de fin, refus…).</summary>
    public async Task CloseGracefullyAsync()
    {
        foreach (var l in _lanes) l.Writer.TryComplete();
        _closing = true;
        _work.Release();
        await Task.WhenAny(_sendLoop, Task.Delay(1500));
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        await _sendLoop;
        await _channel.DisposeAsync();
    }
}
