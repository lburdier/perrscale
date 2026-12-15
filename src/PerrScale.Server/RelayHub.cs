using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace PerrScale.Server;

public enum RelaySide { Controller, Host }

/// <summary>Jetons signés et de courte durée : le relais n'a besoin d'aucune base de données ni de parler à la signalisation.</summary>
public sealed class RelayTokens
{
    private readonly byte[] _secret;

    public RelayTokens(ServerOptions options) => _secret = string.IsNullOrEmpty(options.RelaySecret)
        ? RandomNumberGenerator.GetBytes(32)
        : SHA256.HashData(Encoding.UTF8.GetBytes(options.RelaySecret));

    public string Issue(string session, RelaySide side)
    {
        var body = $"{session}.{side}.{DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds()}";
        return body + "." + Mac(body);
    }

    public (string Session, RelaySide Side)? Validate(string? token)
    {
        if (token is null) return null;
        var cut = token.LastIndexOf('.');
        if (cut < 0) return null;
        var body = token[..cut];
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(body)), Encoding.ASCII.GetBytes(token[(cut + 1)..]))) return null;
        var parts = body.Split('.');
        if (parts.Length != 3 || !Enum.TryParse<RelaySide>(parts[1], out var side) || !long.TryParse(parts[2], out var expiry)) return null;
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= expiry ? (parts[0], side) : null;
    }

    private string Mac(string body) => Convert.ToHexString(HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes(body)));
}

/// <summary>Relie deux WebSockets et recopie des octets déjà chiffrés de bout en bout, qu'il ne peut pas lire.</summary>
public sealed class RelayHub(ServerOptions options, RelayTokens tokens, ILogger<RelayHub> log)
{
    private sealed class Session
    {
        public readonly WebSocket?[] Sockets = new WebSocket?[2];
        public readonly TaskCompletionSource Joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Ended = new();
        public readonly Throttle? Throttle;
        public int Members;
        public Session(double mbps) => Throttle = mbps > 0 ? new Throttle(mbps * 125_000) : null;
    }

    private sealed class Throttle(double bytesPerSecond)
    {
        private double _available = bytesPerSecond;
        private long _last = Stopwatch.GetTimestamp();

        public TimeSpan Consume(int bytes)
        {
            lock (this)
            {
                var now = Stopwatch.GetTimestamp();
                _available = Math.Min(bytesPerSecond, _available + Stopwatch.GetElapsedTime(_last, now).TotalSeconds * bytesPerSecond) - bytes;
                _last = now;
                return _available >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_available / bytesPerSecond);
            }
        }
    }

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private long _bytes;

    public int ActiveSessions => _sessions.Values.Count(s => s.Joined.Task.IsCompleted);
    public long BytesRelayed => Interlocked.Read(ref _bytes);

    public async Task HandleAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var token = tokens.Validate(header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null);
        if (token is null) { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        var (id, side) = token.Value;
        if (!_sessions.ContainsKey(id) && _sessions.Count >= options.MaxRelaySessions) { context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }

        var session = _sessions.GetOrAdd(id, _ => new Session(options.RelayMbpsPerSession));
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        if (Interlocked.CompareExchange(ref session.Sockets[(int)side], socket, null) is not null) return; // jeton déjà utilisé

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.Ended.Token);
        try
        {
            if (Interlocked.Increment(ref session.Members) == 2) { session.Joined.TrySetResult(); log.LogInformation("Relais {Session} établi", id[..8]); }
            await session.Joined.Task.WaitAsync(TimeSpan.FromSeconds(45), cts.Token);
            await PumpAsync(socket, session.Sockets[1 - (int)side]!, session, cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            _sessions.TryRemove(id, out _);
            session.Ended.Cancel();
            try
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private async Task PumpAsync(WebSocket from, WebSocket to, Session session, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var r = await from.ReceiveAsync(buffer.AsMemory(), ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                Interlocked.Add(ref _bytes, r.Count);
                if (session.Throttle?.Consume(r.Count) is { } wait && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                await to.SendAsync(buffer.AsMemory(0, r.Count), WebSocketMessageType.Binary, r.EndOfMessage, ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
