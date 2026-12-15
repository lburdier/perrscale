using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PerrScale.Core.Files;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Transport;
using Xunit.Abstractions;

namespace PerrScale.Tests;

/// <summary>Réseau simulé : relaie les paquets UDP entre deux sockets avec perte, latence et désordre.</summary>
public sealed class LossyLink : IDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    public volatile bool Cut;
    public int Dropped;

    public LossyLink(EndPoint a, EndPoint b, double loss, int latencyMs, int jitterMs)
    {
        _socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true, ReceiveBufferSize = 8 << 20, SendBufferSize = 8 << 20 };
        _socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        _socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback.MapToIPv6(), 0));
        var queue = new PriorityQueue<(byte[], EndPoint), long>();
        _ = Task.Run(async () =>
        {
            var buffer = new byte[2048];
            var random = new Random(42);
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var r = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), _cts.Token);
                    if (Cut || random.NextDouble() < loss) { Interlocked.Increment(ref Dropped); continue; }
                    lock (queue) queue.Enqueue((buffer.AsSpan(0, r.ReceivedBytes).ToArray(), r.RemoteEndPoint.Equals(a) ? b : a), Stopwatch.GetTimestamp() + (latencyMs + random.Next(jitterMs + 1)) * Stopwatch.Frequency / 1000);
                }
                catch (SocketException) { }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            }
        });
        new Thread(() =>
        {
            while (!_cts.IsCancellationRequested)
            {
                while (true)
                {
                    (byte[], EndPoint) item;
                    lock (queue)
                    {
                        if (!queue.TryPeek(out item, out var due) || due > Stopwatch.GetTimestamp()) break;
                        queue.Dequeue();
                    }
                    try { _socket.SendTo(item.Item1, item.Item2); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                }
                Thread.Sleep(1);
            }
        }) { IsBackground = true }.Start();
    }

    public EndPoint EndPoint => _socket.LocalEndPoint!;
    public void Dispose() { _cts.Cancel(); _socket.Dispose(); }
}

public class TransportTests(ITestOutputHelper output)
{
    private static Socket Loopback()
    {
        var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true, ReceiveBufferSize = 4 << 20, SendBufferSize = 1 << 20 };
        s.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        s.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        return s;
    }

    private static (RudpTransport A, RudpTransport B, LossyLink Link) Connect(double loss, int latency, int jitter)
    {
        Socket sa = Loopback(), sb = Loopback();
        var link = new LossyLink(sa.LocalEndPoint!, sb.LocalEndPoint!, loss, latency, jitter);
        return (new RudpTransport(sa, link.EndPoint, 7), new RudpTransport(sb, link.EndPoint, 7), link);
    }

    [Theory]
    [InlineData(0.0, 0, 0)]
    [InlineData(0.01, 20, 5)]
    [InlineData(0.10, 15, 20)]
    public async Task Rudp_livre_tout_dans_l_ordre(double loss, int latency, int jitter)
    {
        var (a, b, link) = Connect(loss, latency, jitter);
        using var _ = link;
        var random = new Random(1);
        var messages = Enumerable.Range(0, 400).Select(i => { var m = new byte[random.Next(1, 30_000)]; random.NextBytes(m); return m; }).ToArray();
        var watch = Stopwatch.StartNew();
        var sender = Task.Run(async () => { foreach (var m in messages) await a.SendAsync(m, default); });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        foreach (var expected in messages)
        {
            var received = await b.ReceiveAsync(cts.Token);
            Assert.True(expected.AsSpan().SequenceEqual(received));
        }
        await sender;
        var mbps = messages.Sum(m => (long)m.Length) * 8 / watch.Elapsed.TotalSeconds / 1e6;
        output.WriteLine($"perte {loss:P0}, latence {latency} ms : {mbps:F0} Mbit/s, {link.Dropped} paquets perdus");
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task Rudp_detecte_une_coupure()
    {
        var (a, b, link) = Connect(0, 0, 0);
        using var _ = link;
        await a.SendAsync(new byte[10], default);
        Assert.NotNull(await b.ReceiveAsync(default));
        link.Cut = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(14));
        Assert.Null(await b.ReceiveAsync(cts.Token));
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task Rudp_fermeture_immediate_vue_par_le_pair()
    {
        var (a, b, link) = Connect(0, 1, 0);
        using var _ = link;
        await a.SendAsync(new byte[] { 1 }, default);
        await a.DisposeAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.NotNull(await b.ReceiveAsync(cts.Token));
        Assert.Null(await b.ReceiveAsync(cts.Token));
        await b.DisposeAsync();
    }

    [Fact]
    public async Task Rudp_recepteur_lent_freine_l_emetteur()
    {
        var (a, b, link) = Connect(0, 0, 0);
        using var _ = link;
        long sent = 0;
        using var stop = new CancellationTokenSource();
        var sender = Task.Run(async () =>
        {
            try { while (true) { await a.SendAsync(new byte[16_000], stop.Token); Interlocked.Add(ref sent, 16_000); } }
            catch (OperationCanceledException) { }
        });
        await Task.Delay(2500); // personne ne lit
        var stalled = Interlocked.Read(ref sent);
        Assert.InRange(stalled, 1_000_000, 24_000_000);
        long read = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (read < stalled + 5_000_000) read += (await b.ReceiveAsync(cts.Token))!.Length; // la lecture relance l'envoi
        stop.Cancel();
        await sender;
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task Percage_nat_puis_transport_direct()
    {
        Socket a = HolePuncher.CreateSocket(), b = HolePuncher.CreateSocket();
        var (ca, cb) = (await HolePuncher.GatherCandidatesAsync(a, [], default), await HolePuncher.GatherCandidatesAsync(b, [], default));
        Assert.NotEmpty(ca);
        var pa = HolePuncher.PunchAsync(a, 99, cb, true, TimeSpan.FromSeconds(5), default);
        var pb = HolePuncher.PunchAsync(b, 99, ca, false, TimeSpan.FromSeconds(5), default);
        var (ea, eb) = (await pa, await pb);
        Assert.NotNull(ea);
        Assert.NotNull(eb);
        await using var ta = new RudpTransport(a, ea, 99);
        await using var tb = new RudpTransport(b, eb, 99);
        await ta.SendAsync(new byte[] { 42 }, default);
        Assert.Equal(42, (await tb.ReceiveAsync(default))![0]);
    }

    [Fact]
    public async Task Percage_nat_abandonne_a_l_echeance()
    {
        using var a = HolePuncher.CreateSocket();
        Assert.Null(await HolePuncher.PunchAsync(a, 1, ["127.0.0.1:9"], true, TimeSpan.FromMilliseconds(400), default));
    }

    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("2001:db8::17")]
    public void Stun_aller_retour(string address)
    {
        var request = Stun.CreateRequest(out var id);
        var expected = new IPEndPoint(IPAddress.Parse(address), 54321);
        Assert.True(Stun.IsRequest(request));
        Assert.Equal(expected, Stun.ParseResponse(Stun.CreateResponse(request, expected), id));
        Assert.Null(Stun.ParseResponse(Stun.CreateResponse(request, expected), new byte[12]));
    }

    private static async Task<(MuxConnection, MuxConnection)> MuxPair()
    {
        var (a, b) = MemoryTransport.Pair();
        var host = DeviceIdentity.Create();
        var accept = SecureChannel.AcceptAsync(b, host, default);
        var c = await SecureChannel.ConnectAsync(a, DeviceIdentity.Create(), host.Id, null, default);
        return (new MuxConnection(c), new MuxConnection(await accept));
    }

    [Fact]
    public async Task Multiplexage_reassemble_les_gros_messages()
    {
        var (a, b) = await MuxPair();
        var big = RandomNumberGenerator.GetBytes(3_000_000);
        await a.SendAsync(Lane.Bulk, MessageType.FileChunk, big);
        await a.SendAsync(Lane.Video, MessageType.VideoFrame, big.AsMemory(0, 500_000));
        await a.SendAsync(Lane.Control, MessageType.Ping, new byte[] { 1 });
        await a.SendAsync(Lane.Control, MessageType.ReleaseKeys, ReadOnlyMemory<byte>.Empty);
        var received = new List<InMessage>();
        for (var i = 0; i < 4; i++) received.Add((await b.ReceiveAsync(default))!);
        Assert.Equal(big, received.Single(m => m.Type == MessageType.FileChunk).Body);
        Assert.Equal(500_000, received.Single(m => m.Type == MessageType.VideoFrame).Body.Length);
        Assert.Empty(received.Single(m => m.Type == MessageType.ReleaseKeys).Body);
        Assert.NotEqual(MessageType.FileChunk, received[0].Type); // le gros message ne bloque pas les autres
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task Fermeture_propre_livre_le_dernier_message()
    {
        var (a, b) = await MuxPair();
        await a.SendAsync(Lane.Control, MessageType.Goodbye, Json.Write(new Goodbye("fin", true)));
        await a.CloseGracefullyAsync();
        Assert.Equal("fin", Json.Read<Goodbye>((await b.ReceiveAsync(default))!.Body).Reason);
        Assert.Null(await b.ReceiveAsync(default));
    }

    // ---------------------------------------------------------------- fichiers

    private static (FileClient, FileServer) Files()
    {
        FileServer server = null!;
        FileClient client = null!;
        client = new FileClient(async (_, type, body) => { var copy = body.ToArray(); await Task.Yield(); await server.HandleAsync(type, copy); });
        server = new FileServer((_, type, body) => { client.Handle(type, body.ToArray()); return ValueTask.CompletedTask; }, new CurrentUserFileAccess());
        return (client, server);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(11_000_000)]
    public async Task Fichier_envoye_puis_recupere_a_l_identique(int size)
    {
        var (client, server) = Files();
        var dir = Directory.CreateTempSubdirectory("perrscale").FullName;
        try
        {
            var source = Path.Combine(dir, "source.bin");
            await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(size));
            var remote = Path.Combine(dir, "distant", "copie été.bin");
            long last = 0;
            await client.UploadAsync(source, remote, false, new SyncProgress(p => last = p.Done));
            Assert.Equal(size, last);
            Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(remote));
            var back = Path.Combine(dir, "retour.bin");
            await client.DownloadAsync(remote, back, false);
            Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(back));
            await Assert.ThrowsAsync<IOException>(() => client.UploadAsync(source, remote, false));
            await client.UploadAsync(source, remote, true);
            Assert.Empty(Directory.GetFiles(dir, "*.part", SearchOption.AllDirectories));
        }
        finally { server.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Explorateur_distant()
    {
        var (client, server) = Files();
        using var _ = server;
        var dir = Directory.CreateTempSubdirectory("perrscale").FullName;
        try
        {
            Assert.NotEmpty((await client.ListAsync("")).Entries!);
            await client.CreateDirectoryAsync(Path.Combine(dir, "nouveau"));
            File.WriteAllText(Path.Combine(dir, "a.txt"), "abc");
            await client.RenameAsync(Path.Combine(dir, "a.txt"), Path.Combine(dir, "b.txt"));
            var entries = (await client.ListAsync(dir)).Entries!;
            Assert.Equal(["nouveau", "b.txt"], entries.Select(e => e.Name));
            Assert.Equal(3, entries[1].Size);
            await client.DeleteAsync(Path.Combine(dir, "nouveau"));
            Assert.Single((await client.ListAsync(dir)).Entries!);
            await Assert.ThrowsAsync<IOException>(() => client.ListAsync(Path.Combine(dir, "absent")));
            await Assert.ThrowsAsync<IOException>(() => client.ListAsync("relatif"));
            await Assert.ThrowsAsync<IOException>(() => client.DeleteAsync(@"C:\"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(@"..\..\Windows\evil.dll", "evil.dll")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("a:b?.txt", "a_b_.txt")]
    [InlineData("..", "fichier")]
    public void Nom_de_fichier_distant_neutralise(string remote, string expected) => Assert.Equal(expected, FileClient.SafeLocalName(remote));

    private sealed class SyncProgress(Action<(long Done, long Total)> report) : IProgress<(long, long)>
    {
        public void Report((long, long) value) => report(value);
    }
}
