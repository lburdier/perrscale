using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using PerrScale.Core.Files;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;
using PerrScale.Desktop;
using PerrScale.Host;

namespace PerrScale.Service;

/// <summary>
/// Mode portable : relie PerrScale à son aide de déverrouillage. L'aide ne montre et ne commande que l'écran de connexion
/// Windows ; tout le reste (bureau, fichiers, presse-papiers) reste assuré par PerrScale, avec les droits de l'utilisateur.
/// </summary>
public sealed class LockScreenLink : IAsyncDisposable
{
    /// <summary>Les images de l'aide sont numérotées à partir d'ici : un accusé de réception revient ainsi au bon expéditeur.</summary>
    internal const uint FirstFrameId = 0x8000_0000;

    private readonly ConcurrentDictionary<int, Session> _sessions = new();
    private readonly SecurityIdentifier _helper;
    private CancellationTokenSource? _open;
    private Task _loop = Task.CompletedTask;
    private volatile WorkerPipe? _pipe;

    /// <param name="helper">Seul compte autorisé à se présenter comme l'aide : SYSTEM, sauf dans les tests.</param>
    public LockScreenLink(SecurityIdentifier? helper = null) => _helper = helper ?? new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

    public bool Active => _pipe is not null;
    public event Action? Changed;

    /// <summary>Attend l'aide sur un canal au nom imprévisible, à lui transmettre.</summary>
    public string Open()
    {
        Close();
        var name = LockScreenHelper.NewPipeName();
        var cts = _open = new CancellationTokenSource();
        var server = CreateServer(name);
        _loop = Task.Run(() => AcceptAsync(name, server, cts.Token));
        return name;
    }

    /// <summary>L'aide s'arrête d'elle-même quand le canal se ferme.</summary>
    public void Close() => Interlocked.Exchange(ref _open, null)?.Cancel();

    private NamedPipeServerStream CreateServer(string name)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(_helper, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1 << 20, 1 << 20, security);
    }

    private async Task AcceptAsync(string name, NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await using (server)
                {
                    await server.WaitForConnectionAsync(ct);
                    var pipe = new WorkerPipe(server);
                    _pipe = pipe;
                    try
                    {
                        foreach (var s in _sessions.Values) await s.AnnounceAsync();
                        Changed?.Invoke();
                        while (await pipe.ReadAsync(ct) is { } f)
                            if (f.Kind == WorkerFrameKind.Message && _sessions.TryGetValue(f.Session, out var s)) s.Receive(f);
                    }
                    finally
                    {
                        _pipe = null;
                        foreach (var s in _sessions.Values) s.HelperLost();
                        Changed?.Invoke();
                    }
                }
                server = CreateServer(name); // aide interrompue : elle est relancée et revient
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException) { }
    }

    private async Task TrySendAsync(WorkerFrame f)
    {
        if (_pipe is not { } pipe) return;
        try { await pipe.WriteAsync(f); } catch (IOException) { }
    }

    public IDesktopSession CreateSession(SessionContext context, DesktopSessionOptions? options = null) => CreateSession(context, send => new DesktopSession(send, options));
    internal IDesktopSession CreateSession(SessionContext context, Func<SendMessage, IDesktopSession> local) => new Session(this, context, local);

    public async ValueTask DisposeAsync()
    {
        Close();
        await _loop;
    }

    private sealed class Session : IDesktopSession
    {
        private readonly LockScreenLink _link;
        private readonly SessionContext _context;
        private readonly IDesktopSession _local;
        private readonly Channel<WorkerFrame>[] _lanes = [Channel.CreateUnbounded<WorkerFrame>(), Channel.CreateUnbounded<WorkerFrame>(), Channel.CreateUnbounded<WorkerFrame>()];
        private readonly SemaphoreSlim _publishing = new(1, 1);
        private volatile DesktopState? _ours, _helpers, _published;
        private byte[]? _view;

        public Session(LockScreenLink link, SessionContext context, Func<SendMessage, IDesktopSession> local)
        {
            (_link, _context, _local) = (link, context, local(SendLocalAsync));
            foreach (var lane in _lanes) _ = Task.Run(() => ForwardAsync(lane.Reader));
        }

        private int Id => _context.SessionId;

        public void Start()
        {
            _link._sessions[Id] = this;
            _ = AnnounceAsync();
            _local.Start();
        }

        public async Task AnnounceAsync()
        {
            await _link.TrySendAsync(new WorkerFrame(WorkerFrameKind.Start, Id));
            if (_view is { } view) await ToHelperAsync(MessageType.ViewSettings, view);
        }

        private Task ToHelperAsync(MessageType type, ReadOnlyMemory<byte> body) => _link.TrySendAsync(new WorkerFrame(WorkerFrameKind.Message, Id, Lane.Control, type, body));

        public async ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body)
        {
            switch (type)
            {
                case MessageType.ViewSettings:
                    _view = body.ToArray();
                    await ToHelperAsync(type, body);
                    break;
                case MessageType.ReleaseKeys: await ToHelperAsync(type, body); break;
                case MessageType.FrameAck when body.Length == 4 && BitConverter.ToUInt32(body.Span) >= FirstFrameId:
                case MessageType.Mouse or MessageType.Key or MessageType.TypeText or MessageType.Unlock when _helpers is not null:
                    await ToHelperAsync(type, body);
                    return;
            }
            await _local.HandleAsync(type, body);
        }

        private async ValueTask SendLocalAsync(Lane lane, MessageType type, ReadOnlyMemory<byte> body)
        {
            if (type != MessageType.DesktopState) { await _context.Send(lane, type, body); return; }
            _ours = Json.Read<DesktopState>(body.Span);
            await PublishAsync();
        }

        public void Receive(WorkerFrame f) => _lanes[(int)f.Lane].Writer.TryWrite(f);

        private async Task ForwardAsync(ChannelReader<WorkerFrame> reader)
        {
            try
            {
                await foreach (var f in reader.ReadAllAsync())
                {
                    if (f.Type != MessageType.DesktopState) { await _context.Send(f.Lane, f.Type, f.Body); continue; }
                    _helpers = Json.Read<DesktopState>(f.Body.Span) is { Status: DesktopStatus.Locked } locked ? locked : null;
                    await PublishAsync();
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException) { }
        }

        public void HelperLost()
        {
            _helpers = null;
            _ = PublishLaterAsync(0);
        }

        /// <summary>L'écran de connexion vu par l'aide l'emporte sur notre propre « écran inaccessible ».</summary>
        private async Task PublishAsync(bool settled = false)
        {
            await _publishing.WaitAsync();
            try
            {
                if ((_helpers ?? _ours) is not { } state || state == _published) return;
                // Les deux processus ne remarquent pas le verrouillage au même instant : laisser à l'autre le temps de parler.
                if (!settled && _link.Active && state.Status == DesktopStatus.SecureUnavailable) { _ = PublishLaterAsync(1200); return; }
                _published = state;
                await _context.Send(Lane.Control, MessageType.DesktopState, Json.Write(state));
            }
            finally { _publishing.Release(); }
        }

        private async Task PublishLaterAsync(int delay)
        {
            await Task.Delay(delay);
            try { await PublishAsync(settled: true); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _link._sessions.TryRemove(Id, out _);
            await _link.TrySendAsync(new WorkerFrame(WorkerFrameKind.Stop, Id));
            foreach (var lane in _lanes) lane.Writer.TryComplete();
            await _local.DisposeAsync();
        }
    }
}
