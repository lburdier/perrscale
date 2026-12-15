using System.Net.WebSockets;

namespace PerrScale.Core.Transport;

/// <summary>Transport de secours : une WebSocket vers le serveur relais (traverse proxys et pare-feux sur le port 443).</summary>
public sealed class WebSocketTransport(WebSocket socket, string description) : ITransport
{
    public const int MaxMessage = 64 * 1024;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly byte[] _buffer = new byte[MaxMessage];

    public TransportKind Kind => TransportKind.Relay;
    public string Description => description;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { await socket.SendAsync(message, WebSocketMessageType.Binary, true, ct); }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { throw new IOException("Relais déconnecté.", e); }
        finally { _sendLock.Release(); }
    }

    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            var length = 0;
            while (true)
            {
                if (length == _buffer.Length) throw new InvalidDataException("Message du relais trop grand.");
                var r = await socket.ReceiveAsync(_buffer.AsMemory(length), ct);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                length += r.Count;
                if (r.EndOfMessage) return _buffer.AsSpan(0, length).ToArray();
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        socket.Dispose();
    }
}
