using System.Buffers.Binary;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;

namespace PerrScale.Service;

internal enum WorkerFrameKind : byte { Start, Stop, Message, SecureAttention, DisconnectAll }

internal readonly record struct WorkerFrame(WorkerFrameKind Kind, int Session = 0, Lane Lane = Lane.Control, MessageType Type = 0, ReadOnlyMemory<byte> Body = default);

/// <summary>Trames échangées entre le service (réseau, sécurité) et le processus de bureau (écran, clavier).</summary>
internal sealed class WorkerPipe(Stream stream)
{
    private const int Header = 12, MaxBody = 64 * 1024 * 1024;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task WriteAsync(WorkerFrame f, CancellationToken ct = default)
    {
        var header = new byte[Header];
        BinaryPrimitives.WriteInt32LittleEndian(header, f.Body.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), f.Session);
        header[8] = (byte)f.Kind;
        header[9] = (byte)f.Lane;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), (ushort)f.Type);
        await _lock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(header, ct);
            if (f.Body.Length > 0) await stream.WriteAsync(f.Body, ct);
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException) { throw new IOException("Processus de bureau arrêté.", e); }
        finally { _lock.Release(); }
    }

    public async Task<WorkerFrame?> ReadAsync(CancellationToken ct = default)
    {
        var header = new byte[Header];
        try
        {
            if (await stream.ReadAtLeastAsync(header, Header, throwOnEndOfStream: false, ct) < Header) return null;
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 0 or > MaxBody || header[8] > (byte)WorkerFrameKind.DisconnectAll || header[9] > 2) throw new InvalidDataException("Trame interne invalide.");
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, ct);
            return new WorkerFrame((WorkerFrameKind)header[8], BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)), (Lane)header[9], (MessageType)BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10)), body);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { return null; }
    }
}
