using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;
using PerrScale.Desktop;
using PerrScale.Host;

namespace PerrScale.Service;

/// <summary>Démarre le processus de bureau et renvoie son identifiant. Remplaçable pour les tests.</summary>
public delegate int WorkerLauncher(uint session, string pipeName);

/// <summary>
/// Les connexions réseau vivent dans le service ; seul l'accès à l'écran passe par un processus auxiliaire, relancé dans la
/// bonne session Windows à chaque ouverture, fermeture ou changement de session. C'est ce qui maintient l'accès distant.
/// </summary>
public sealed class WorkerSupervisor : IAsyncDisposable
{
    private sealed class ProxySession : IDesktopSession
    {
        private readonly WorkerSupervisor _owner;
        private readonly SessionContext _context;
        private readonly Channel<WorkerFrame>[] _lanes = [Channel.CreateUnbounded<WorkerFrame>(), Channel.CreateUnbounded<WorkerFrame>(), Channel.CreateUnbounded<WorkerFrame>()];
        public byte[]? View;

        public ProxySession(WorkerSupervisor owner, SessionContext context)
        {
            (_owner, _context) = (owner, context);
            // Une file par voie : un transfert de fichier lent ne retient ni l'image ni les autres sessions.
            // Leur taille reste bornée par les accusés de réception (images et fichiers).
            foreach (var lane in _lanes) _ = Task.Run(() => ForwardAsync(lane.Reader));
        }

        public int Id => _context.SessionId;
        public WorkerFrame StartFrame => new(WorkerFrameKind.Start, Id, Body: Encoding.UTF8.GetBytes(_context.PeerName));

        public void Start()
        {
            _owner._sessions[Id] = this;
            _owner._demand.Release();
            _ = _owner.TrySendAsync(StartFrame);
        }

        public async ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body)
        {
            if (type == MessageType.ViewSettings) View = body.ToArray();
            await _owner.TrySendAsync(new WorkerFrame(WorkerFrameKind.Message, Id, Lane.Control, type, body));
        }

        public void Receive(WorkerFrame f) => _lanes[(int)f.Lane].Writer.TryWrite(f);

        private async Task ForwardAsync(ChannelReader<WorkerFrame> reader)
        {
            try { await foreach (var f in reader.ReadAllAsync()) await _context.Send(f.Lane, f.Type, f.Body); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _owner._sessions.TryRemove(Id, out _);
            await _owner.TrySendAsync(new WorkerFrame(WorkerFrameKind.Stop, Id));
            foreach (var lane in _lanes) lane.Writer.TryComplete();
        }
    }

    private readonly ConcurrentDictionary<int, ProxySession> _sessions = new();
    private readonly SemaphoreSlim _demand = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly WorkerLauncher _launch;
    private readonly Func<uint> _activeSession;
    private readonly Task _loop;
    private CancellationTokenSource? _current;
    private volatile WorkerPipe? _pipe;
    private uint _workerSession = ServiceNative.NoSession;

    public WorkerSupervisor(WorkerLauncher? launch = null, Func<uint>? activeSession = null)
    {
        _launch = launch ?? ((session, pipe) => ServiceNative.LaunchInSession(session, $"\"{Environment.ProcessPath}\" --worker {pipe}"));
        _activeSession = activeSession ?? ServiceNative.WTSGetActiveConsoleSessionId;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>La personne devant l'ordinateur a cliqué sur « Déconnecter » dans le bandeau.</summary>
    public event Action? DisconnectRequested;
    public event Action? SecureAttentionRequested;

    public IDesktopSession CreateSession(SessionContext context) => new ProxySession(this, context);

    /// <summary>À appeler à chaque événement de session Windows.</summary>
    public void SessionChanged()
    {
        if (_pipe is not null && _activeSession() != _workerSession) try { _current?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task<bool> TrySendAsync(WorkerFrame f)
    {
        if (_pipe is not { } pipe) return false;
        try { await pipe.WriteAsync(f, _cts.Token); return true; }
        catch (Exception e) when (e is IOException or OperationCanceledException) { return false; }
    }

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                // Aucun processus auxiliaire (donc aucune consommation) tant que personne n'est connecté.
                while (_sessions.IsEmpty) await _demand.WaitAsync(_cts.Token);
                var session = _activeSession();
                if (session == ServiceNative.NoSession) { await Task.Delay(300, _cts.Token); continue; }
                var started = Environment.TickCount64;
                await RunWorkerAsync(session);
                foreach (var s in _sessions.Values)
                    s.Receive(new WorkerFrame(WorkerFrameKind.Message, s.Id, Lane.Control, MessageType.DesktopState, Json.Write(new DesktopState(DesktopStatus.Switching, "Changement de session Windows en cours…"))));
                if (Environment.TickCount64 - started < 3000) await Task.Delay(1000, _cts.Token); // évite une boucle de relance serrée
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
            {
                try { await Task.Delay(1000, _cts.Token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task RunWorkerAsync(uint session)
    {
        var name = "PerrScale.Worker." + Guid.NewGuid().ToString("N");
        // Le canal interne n'est accessible qu'au compte du service.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1 << 20, 1 << 20, security);
        using var cts = _current = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var processId = _launch(session, name);
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await server.WaitForConnectionAsync(timeout.Token);
            }
            if (!ServiceNative.GetNamedPipeClientProcessId(server.SafePipeHandle, out var client) || client != processId) throw new IOException("Processus de bureau inattendu.");

            var pipe = new WorkerPipe(server);
            _workerSession = session;
            _pipe = pipe;
            foreach (var s in _sessions.Values)
            {
                await pipe.WriteAsync(s.StartFrame, cts.Token);
                if (s.View is { } view) await pipe.WriteAsync(new WorkerFrame(WorkerFrameKind.Message, s.Id, Lane.Control, MessageType.ViewSettings, view), cts.Token);
            }
            if (_activeSession() != session) return;

            _ = StopWhenIdleAsync(cts);
            while (await pipe.ReadAsync(cts.Token) is { } f)
            {
                switch (f.Kind)
                {
                    case WorkerFrameKind.Message when _sessions.TryGetValue(f.Session, out var s): s.Receive(f); break;
                    case WorkerFrameKind.SecureAttention: SecureAttentionRequested?.Invoke(); break;
                    case WorkerFrameKind.DisconnectAll: DisconnectRequested?.Invoke(); break;
                }
            }
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { }
        finally
        {
            _pipe = null;
            cts.Cancel();
            Kill(processId);
        }
    }

    private async Task StopWhenIdleAsync(CancellationTokenSource worker)
    {
        try
        {
            var idle = 0;
            while (idle < 30)
            {
                await Task.Delay(1000, worker.Token);
                idle = _sessions.IsEmpty ? idle + 1 : 0;
            }
            worker.Cancel();
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
    }

    private static void Kill(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            if (!p.WaitForExit(1500)) p.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _loop;
    }
}
