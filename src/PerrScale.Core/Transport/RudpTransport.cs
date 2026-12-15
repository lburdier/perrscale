using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace PerrScale.Core.Transport;

/// <summary>
/// Transport fiable et ordonné au-dessus d'UDP, pour les connexions directes (P2P) :
/// accusés sélectifs, détection de perte par ordre d'envoi, fenêtre de congestion et contrôle de flux.
/// </summary>
public sealed class RudpTransport : ITransport
{
    private const int DataHeader = UdpPacket.HeaderSize + 4 + 4 + 1; // seq, horodatage, drapeaux
    private const int MaxPayload = UdpPacket.MaxSize - DataHeader;
    private const int WindowSize = 8192;                             // puissance de 2
    private const int Mask = WindowSize - 1;
    private const int MaxSackRanges = 32;
    private const int SendBufferLimit = 192 * 1024;
    private const int ReceiveBufferLimit = 8 * 1024 * 1024;
    private const int MaxMessage = 1024 * 1024;
    private const int DeadAfterMs = 10_000;
    private const int MinWindow = 24;

    private sealed class Outgoing
    {
        public required byte[] Packet;
        public uint Seq;
        public long SentAt;
        public long Order;
        public bool Acked, Lost;
        public int Transmissions;
    }

    private readonly Socket _socket;
    private readonly EndPoint _remote;
    private readonly ulong _connectionId;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Émission
    private readonly Outgoing?[] _sendWindow = new Outgoing?[WindowSize];
    private readonly Queue<Outgoing> _pending = new();
    private int _pendingBytes;
    private TaskCompletionSource? _roomSignal;
    private uint _sendBase, _sendNext, _enqueueNext;
    private int _inFlight;
    private int _lostCount;
    private long _order, _highestAckedOrder = -1;
    private double _cwnd = 32, _ssthresh = double.MaxValue;
    private double _srtt, _rttVar, _minRtt = double.MaxValue;
    private long _minRttAt;
    private long _recoveryUntilOrder = -1;
    private long _deliveredInRound, _lostInRound;
    private int _peerWindow = 256;

    // Réception
    private readonly (byte[]? Data, bool End)[] _receiveWindow = new (byte[]?, bool)[WindowSize];
    private uint _receiveBase, _receiveHighest;
    private readonly List<byte[]> _partial = [];
    private int _partialBytes;
    private long _queuedBytes;
    private bool _windowWasClosed;
    private int _unacked;
    private uint _lastTimestamp;
    private readonly Channel<byte[]> _inbox = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });

    private long _lastHeard, _lastSent;
    private bool _closed;
    private readonly Task _receiveLoop, _timerLoop;

    public RudpTransport(Socket socket, EndPoint remote, ulong connectionId)
    {
        (_socket, _remote, _connectionId) = (socket, remote, connectionId);
        _lastHeard = Now;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _timerLoop = Task.Run(TimerLoopAsync);
    }

    public TransportKind Kind => TransportKind.Direct;
    public string Description => _remote is IPEndPoint { Address.IsIPv4MappedToIPv6: true } ep
        ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port).ToString() : _remote.ToString()!;

    public double RoundTripMs { get { lock (_gate) return _srtt; } }

    private long Now => _clock.ElapsedMilliseconds;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        if (message.Length is 0 or > MaxMessage) throw new ArgumentOutOfRangeException(nameof(message));
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_closed) throw new IOException("Connexion directe fermée.");
                if (_pendingBytes < SendBufferLimit)
                {
                    for (var offset = 0; offset < message.Length; offset += MaxPayload)
                    {
                        var size = Math.Min(MaxPayload, message.Length - offset);
                        var packet = new byte[DataHeader + size];
                        var seq = _enqueueNext++;
                        UdpPacket.WriteHeader(packet, PacketType.Data, _connectionId);
                        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(UdpPacket.HeaderSize), seq);
                        packet[UdpPacket.HeaderSize + 8] = (byte)(offset + size == message.Length ? 1 : 0);
                        message.Span.Slice(offset, size).CopyTo(packet.AsSpan(DataHeader));
                        _pending.Enqueue(new Outgoing { Packet = packet, Seq = seq });
                        _pendingBytes += packet.Length;
                    }
                    Flush();
                    return;
                }
                _roomSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _roomSignal.Task;
            }
            await wait.WaitAsync(ct);
        }
    }

    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            var message = await _inbox.Reader.ReadAsync(ct);
            lock (_gate)
            {
                _queuedBytes -= message.Length;
                if (_windowWasClosed && _queuedBytes < ReceiveBufferLimit / 2 && !_closed) SendAck();
            }
            return message;
        }
        catch (ChannelClosedException) { return null; }
    }

    // ---------------------------------------------------------------- émission (sous _gate)

    private void Flush()
    {
        // D'abord les retransmissions, puis les nouveaux paquets.
        if (_lostCount > 0)
        {
            for (var seq = _sendBase; seq != _sendNext && _lostCount > 0 && _inFlight < (int)_cwnd; seq++)
            {
                var o = _sendWindow[seq & Mask];
                if (o is { Lost: true }) { o.Lost = false; _lostCount--; Transmit(o); }
            }
        }
        while (_pending.Count > 0 && _inFlight < Math.Min((int)_cwnd, Math.Max(1, _peerWindow)) && _sendNext - _sendBase < WindowSize - 1)
        {
            var o = _pending.Dequeue();
            _pendingBytes -= o.Packet.Length;
            _sendWindow[o.Seq & Mask] = o;
            _sendNext = o.Seq + 1;
            Transmit(o);
        }
        if (_pendingBytes < SendBufferLimit && _roomSignal is { } signal) { _roomSignal = null; signal.TrySetResult(); }
    }

    private void Transmit(Outgoing o)
    {
        o.SentAt = Now;
        o.Order = _order++;
        o.Transmissions++;
        _inFlight++;
        BinaryPrimitives.WriteUInt32LittleEndian(o.Packet.AsSpan(UdpPacket.HeaderSize + 4), (uint)o.SentAt);
        SendRaw(o.Packet);
    }

    private void SendRaw(ReadOnlySpan<byte> packet)
    {
        _lastSent = Now;
        try { _socket.SendTo(packet, SocketFlags.None, _remote); }
        catch (SocketException) { /* perte locale : la retransmission s'en charge */ }
        catch (ObjectDisposedException) { }
    }

    private void HandleAck(ReadOnlySpan<byte> p)
    {
        if (p.Length < UdpPacket.HeaderSize + 13) return;
        var body = p[UdpPacket.HeaderSize..];
        var cumulative = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var echo = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        int ranges = body[12];
        if (cumulative - _sendBase > _sendNext - _sendBase) return; // ancien ou aberrant
        if (body.Length < 13 + ranges * 8) return;
        _peerWindow = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(body[4..]), WindowSize);

        var delivered = 0;
        for (var seq = _sendBase; seq != cumulative; seq++) delivered += MarkAcked(seq);
        for (var i = 0; i < ranges; i++)
        {
            var start = BinaryPrimitives.ReadUInt32LittleEndian(body[(13 + i * 8)..]);
            var end = BinaryPrimitives.ReadUInt32LittleEndian(body[(17 + i * 8)..]);
            if (start - _sendBase >= _sendNext - _sendBase || end - _sendBase > _sendNext - _sendBase || end - start > WindowSize) continue;
            for (var seq = start; seq != end; seq++) delivered += MarkAcked(seq);
        }
        while (_sendBase != _sendNext && _sendWindow[_sendBase & Mask] is { Acked: true })
        {
            _sendWindow[_sendBase & Mask] = null;
            _sendBase++;
        }

        if (delivered > 0)
        {
            UpdateRtt((uint)Now - echo);
            if (ranges > 0) DetectLosses(Now);
            GrowWindow(delivered);
        }
        Flush();
    }

    private int MarkAcked(uint seq)
    {
        var o = _sendWindow[seq & Mask];
        if (o is null || o.Seq != seq || o.Acked) return 0;
        o.Acked = true;
        if (o.Lost) { o.Lost = false; _lostCount--; }
        else _inFlight--;
        if (o.Order > _highestAckedOrder) _highestAckedOrder = o.Order;
        return 1;
    }

    private void UpdateRtt(uint sampleMs)
    {
        if (sampleMs > 60_000) return;
        double sample = Math.Max(1, sampleMs);
        if (_srtt == 0) { _srtt = sample; _rttVar = sample / 2; }
        else
        {
            _rttVar = 0.75 * _rttVar + 0.25 * Math.Abs(_srtt - sample);
            _srtt = 0.875 * _srtt + 0.125 * sample;
        }
        if (sample <= _minRtt || Now - _minRttAt > 10_000) { _minRtt = sample; _minRttAt = Now; }
    }

    /// <summary>
    /// Un paquet est perdu si un autre, émis après lui, est arrivé ET qu'il a dépassé l'aller-retour normal d'une marge.
    /// La marge en temps (et non en nombre de paquets) évite de confondre désordre et perte sur le Wi-Fi ou la 4G.
    /// </summary>
    private bool DetectLosses(long now)
    {
        var found = false;
        var limit = _srtt + Math.Max(10, Math.Max(_srtt / 4, 2 * _rttVar));
        for (var seq = _sendBase; seq != _sendNext; seq++)
        {
            var o = _sendWindow[seq & Mask];
            if (o is null || o.Acked || o.Lost || o.Order >= _highestAckedOrder || now - o.SentAt <= limit) continue;
            MarkLost(o);
            found = true;
        }
        return found;
    }

    private void MarkLost(Outgoing o)
    {
        o.Lost = true;
        _lostCount++;
        _inFlight--;
        _lostInRound++;
        if (o.Order > _recoveryUntilOrder)
        {
            // Une seule réduction par aller-retour. Des pertes sans allongement du délai sont dues au support (Wi-Fi), pas à
            // une saturation : ralentir n'y changerait rien. Avec allongement du délai, la réduction est franche.
            var lossRate = _lostInRound / (double)Math.Max(1, _lostInRound + _deliveredInRound);
            var saturated = _srtt - _minRtt > Math.Max(25, _minRtt * 0.5);
            var factor = saturated ? (lossRate < 0.02 ? 0.9 : 0.7) : lossRate < 0.05 ? 1 : lossRate < 0.15 ? 0.95 : 0.7;
            _cwnd = Math.Max(MinWindow, _cwnd * factor);
            if (factor < 1) _ssthresh = _cwnd;
            _recoveryUntilOrder = _order;
            _lostInRound = _deliveredInRound = 0;
        }
    }

    private void GrowWindow(int delivered)
    {
        _deliveredInRound += delivered;
        // N'augmenter que si la fenêtre est réellement utilisée.
        if (_inFlight + delivered < _cwnd * 0.7) return;
        var queueing = _srtt - _minRtt;
        if (_cwnd < _ssthresh)
        {
            if (queueing > Math.Max(15, _minRtt * 0.5)) _ssthresh = _cwnd; // le tampon du routeur se remplit
            else _cwnd += delivered;
        }
        else if (queueing > Math.Max(60, _minRtt)) _cwnd = Math.Max(MinWindow, _cwnd - delivered * 0.1);
        else _cwnd += delivered * Math.Max(1, _cwnd * 0.06) / _cwnd;
        _cwnd = Math.Min(_cwnd, WindowSize - 2);
    }

    // ---------------------------------------------------------------- réception

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[2048];
        var any = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var r = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token);
                if (r.RemoteEndPoint.Equals(_remote)) HandlePacket(buffer.AsSpan(0, r.ReceivedBytes));
            }
            catch (SocketException) { await Task.Delay(5); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { break; }
        }
    }

    private void HandlePacket(ReadOnlySpan<byte> packet)
    {
        if (!UdpPacket.TryParse(packet, _connectionId, out var type)) return;
        lock (_gate)
        {
            if (_closed) return;
            _lastHeard = Now;
            switch (type)
            {
                case PacketType.Data:
                    HandleData(packet);
                    if (_unacked >= 8 || _unacked > 0 && SocketIdle()) SendAck();
                    break;
                case PacketType.Ack: HandleAck(packet); break;
                case PacketType.Ping: SendAck(); break;
                // L'accusé de nomination a pu se perdre : on le renvoie.
                case PacketType.Nominate: SendRaw(UdpPacket.Simple(PacketType.NominateAck, _connectionId)); break;
                case PacketType.Punch: SendRaw(UdpPacket.Simple(PacketType.PunchAck, _connectionId)); break;
                case PacketType.Close: Close(notify: false); break;
            }
        }
    }

    private bool SocketIdle()
    {
        try { return _socket.Available == 0; } catch (ObjectDisposedException) { return true; }
    }

    private void HandleData(ReadOnlySpan<byte> p)
    {
        if (p.Length <= DataHeader) return;
        var seq = BinaryPrimitives.ReadUInt32LittleEndian(p[UdpPacket.HeaderSize..]);
        _lastTimestamp = BinaryPrimitives.ReadUInt32LittleEndian(p[(UdpPacket.HeaderSize + 4)..]);
        _unacked++;
        var offset = seq - _receiveBase;
        if (offset >= WindowSize) return;                          // doublon ancien ou hors fenêtre
        ref var slot = ref _receiveWindow[seq & Mask];
        if (slot.Data is not null) return;
        slot = (p[DataHeader..].ToArray(), (p[UdpPacket.HeaderSize + 8] & 1) != 0);
        if (seq + 1 - _receiveBase > _receiveHighest - _receiveBase || _receiveHighest - _receiveBase > WindowSize) _receiveHighest = seq + 1;

        while (_receiveWindow[_receiveBase & Mask] is { Data: { } data } ready)
        {
            _receiveWindow[_receiveBase & Mask] = default;
            _receiveBase++;
            _partial.Add(data);
            _partialBytes += data.Length;
            if (_partialBytes > MaxMessage) { Close(notify: true); return; }
            if (!ready.End) continue;
            var message = new byte[_partialBytes];
            var at = 0;
            foreach (var part in _partial) { part.CopyTo(message, at); at += part.Length; }
            _partial.Clear();
            _partialBytes = 0;
            _queuedBytes += message.Length;
            _inbox.Writer.TryWrite(message);
        }
    }

    private void SendAck()
    {
        _unacked = 0;
        Span<byte> p = stackalloc byte[UdpPacket.HeaderSize + 13 + MaxSackRanges * 8];
        UdpPacket.WriteHeader(p, PacketType.Ack, _connectionId);
        var body = p[UdpPacket.HeaderSize..];
        var free = Math.Max(0, ReceiveBufferLimit - _queuedBytes) / MaxPayload;
        _windowWasClosed = free < WindowSize / 8;
        BinaryPrimitives.WriteUInt32LittleEndian(body, _receiveBase);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], (uint)Math.Min(free, WindowSize));
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..], _lastTimestamp);

        // Plages reçues au-delà du premier trou ; les plus récentes d'abord pour la détection de perte.
        var count = 0;
        var seq = _receiveHighest;
        while (seq - _receiveBase is > 0 and <= WindowSize && count < MaxSackRanges)
        {
            while (seq != _receiveBase && _receiveWindow[(seq - 1) & Mask].Data is null) seq--;
            if (seq == _receiveBase) break;
            var end = seq;
            while (seq != _receiveBase && _receiveWindow[(seq - 1) & Mask].Data is not null) seq--;
            BinaryPrimitives.WriteUInt32LittleEndian(body[(13 + count * 8)..], seq);
            BinaryPrimitives.WriteUInt32LittleEndian(body[(17 + count * 8)..], end);
            count++;
        }
        body[12] = (byte)count;
        SendRaw(p[..(UdpPacket.HeaderSize + 13 + count * 8)]);
    }

    // ---------------------------------------------------------------- minuterie

    private async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
                if (!Tick()) return;
        }
        catch (OperationCanceledException) { }
    }

    private bool Tick()
    {
        lock (_gate)
        {
            if (_closed) return false;
            var now = Now;
            if (now - _lastHeard > DeadAfterMs) { Close(notify: true); return false; }
            if (_unacked > 0) SendAck();

            if (_inFlight > 0)
            {
                var rto = _srtt == 0 ? 500 : Math.Clamp(_srtt + 4 * _rttVar, 120, 3000);
                var timedOut = _highestAckedOrder >= 0 && DetectLosses(now);
                for (var seq = _sendBase; seq != _sendNext; seq++)
                {
                    var o = _sendWindow[seq & Mask];
                    if (o is null || o.Acked || o.Lost) continue;
                    if (now - o.SentAt <= rto * (1 << Math.Min(3, o.Transmissions - 1))) continue;
                    MarkLost(o);
                    timedOut = true;
                }
                if (timedOut) Flush();
            }
            else if (_pending.Count > 0 || _lostCount > 0) Flush();

            // Maintient l'ouverture NAT et débloque une fenêtre de réception fermée.
            if (now - _lastSent > 2000 || _peerWindow == 0 && now - _lastSent > 200)
                SendRaw(UdpPacket.Simple(PacketType.Ping, _connectionId));
            return true;
        }
    }

    private void Close(bool notify)
    {
        if (_closed) return;
        _closed = true;
        if (notify) for (var i = 0; i < 3; i++) SendRaw(UdpPacket.Simple(PacketType.Close, _connectionId));
        _inbox.Writer.TryComplete();
        _roomSignal?.TrySetResult();
        _cts.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        // Laisse partir les derniers messages (motif de refus, fin de session) avant de fermer.
        var deadline = Now + 500;
        while (Now < deadline)
        {
            lock (_gate) if (_closed || _pending.Count == 0 && _sendBase == _sendNext) break;
            await Task.Delay(10);
        }
        lock (_gate) Close(notify: true);
        _socket.Dispose();
        await Task.WhenAll(_receiveLoop, _timerLoop);
    }
}
