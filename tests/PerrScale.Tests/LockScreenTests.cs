using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Win32;
using PerrScale.Core.Protocol;
using PerrScale.Core.Transport;
using PerrScale.Desktop;
using PerrScale.Host;
using PerrScale.Service;

namespace PerrScale.Tests;

/// <summary>Déverrouillage sans service : aiguillage entre PerrScale et son aide, jouée ici par le test.</summary>
public class LockScreenTests
{
    private sealed class Local(Core.Files.SendMessage send) : IDesktopSession
    {
        public readonly ConcurrentQueue<MessageType> Received = new();
        public void Start() => _ = State(DesktopStatus.Normal);
        public Task State(DesktopStatus status, string? message = null) => send(Lane.Control, MessageType.DesktopState, Json.Write(new DesktopState(status, message))).AsTask();
        public ValueTask HandleAsync(MessageType type, ReadOnlyMemory<byte> body) { Received.Enqueue(type); return default; }
        public ValueTask DisposeAsync() => default;
    }

    private sealed class Scene : IAsyncDisposable
    {
        public readonly LockScreenLink Link = new(WindowsIdentity.GetCurrent().User);
        public readonly ConcurrentQueue<DesktopState> States = new();
        public readonly ConcurrentQueue<MessageType> Sent = new();
        public Local Local = null!;
        public IDesktopSession Session = null!;
        public NamedPipeClientStream? Stream;
        public WorkerPipe? Helper;

        public Scene Start()
        {
            Session = Link.CreateSession(new SessionContext(7, "123456789012", "Test", (_, type, body) =>
            {
                Sent.Enqueue(type);
                if (type == MessageType.DesktopState) States.Enqueue(Json.Read<DesktopState>(body.Span));
                return default;
            }), send => Local = new Local(send));
            Session.Start();
            return this;
        }

        public async Task Connect()
        {
            Stream = new NamedPipeClientStream(".", Link.Open(), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await Stream.ConnectAsync(5000);
            Helper = new WorkerPipe(Stream);
            Assert.Equal((WorkerFrameKind.Start, 7), await Next());
            await Wait.Until(() => Link.Active, "aide reliée");
        }

        public async Task<(WorkerFrameKind, int)> Next() => await Helper!.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } f ? (f.Kind, f.Session) : default;
        public async Task<MessageType> NextMessage() => (await Helper!.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5)))!.Value.Type;
        public Task Say(DesktopState state) => Helper!.WriteAsync(new WorkerFrame(WorkerFrameKind.Message, 7, Lane.Control, MessageType.DesktopState, Json.Write(state)));
        public Task Until(DesktopStatus status) => Wait.Until(() => States.LastOrDefault()?.Status == status, $"état {status}");
        public async ValueTask DisposeAsync() { await Session.DisposeAsync(); Stream?.Dispose(); await Link.DisposeAsync(); }
    }

    private static readonly DesktopState Locked = new(DesktopStatus.Locked, null, CanUnlock: true);

    [Fact]
    public async Task Sans_aide_rien_ne_change()
    {
        await using var s = new Scene().Start();
        await s.Until(DesktopStatus.Normal);
        await s.Local.State(DesktopStatus.SecureUnavailable, "verrouillé");
        await s.Until(DesktopStatus.SecureUnavailable);
        await s.Session.HandleAsync(MessageType.Unlock, Json.Write(new UnlockRequest("x")));
        Assert.Equal([MessageType.Unlock], s.Local.Received);
    }

    [Fact]
    public async Task Verrouillage_puis_deverrouillage()
    {
        await using var s = new Scene().Start();
        await s.Connect();
        await s.Until(DesktopStatus.Normal);

        // L'aide et PerrScale remarquent le verrouillage chacun de leur côté : le contrôleur ne voit que l'écran de connexion.
        await s.Local.State(DesktopStatus.SecureUnavailable, "verrouillé");
        await s.Say(Locked);
        await s.Until(DesktopStatus.Locked);
        Assert.True(s.States.Last().CanUnlock);
        await Task.Delay(1500);
        Assert.DoesNotContain(s.States, x => x.Status == DesktopStatus.SecureUnavailable);

        await s.Session.HandleAsync(MessageType.Mouse, new byte[4]);
        Assert.Equal(MessageType.Mouse, await s.NextMessage());
        await s.Session.HandleAsync(MessageType.Unlock, Json.Write(new UnlockRequest("x")));
        Assert.Equal(MessageType.Unlock, await s.NextMessage());
        Assert.Empty(s.Local.Received);

        await s.Say(new DesktopState(DesktopStatus.Normal));
        await s.Local.State(DesktopStatus.Normal);
        await s.Until(DesktopStatus.Normal);
        await s.Session.HandleAsync(MessageType.Key, new byte[4]);
        Assert.Equal([MessageType.Key], s.Local.Received);
        Assert.DoesNotContain(s.States, x => x.Status == DesktopStatus.SecureUnavailable);
    }

    [Fact]
    public async Task Les_fichiers_et_le_presse_papiers_ne_passent_jamais_par_l_aide()
    {
        await using var s = new Scene().Start();
        await s.Connect();
        await s.Say(Locked);
        await s.Until(DesktopStatus.Locked);
        MessageType[] ours = [MessageType.FileRequest, MessageType.Clipboard, MessageType.PowerRequest, MessageType.RenderLaunch];
        foreach (var type in ours) await s.Session.HandleAsync(type, new byte[4]);
        await s.Session.HandleAsync(MessageType.Key, new byte[4]);
        Assert.Equal(MessageType.Key, await s.NextMessage()); // seul message reçu par l'aide
        Assert.Equal(ours, s.Local.Received);
    }

    [Fact]
    public async Task Les_accuses_de_reception_reviennent_au_bon_expediteur()
    {
        await using var s = new Scene().Start();
        await s.Connect();
        await s.Session.HandleAsync(MessageType.FrameAck, BitConverter.GetBytes(12u));
        Assert.Equal([MessageType.FrameAck], s.Local.Received);
        await s.Session.HandleAsync(MessageType.FrameAck, BitConverter.GetBytes(LockScreenLink.FirstFrameId + 1));
        Assert.Equal(MessageType.FrameAck, await s.NextMessage());
        Assert.Single(s.Local.Received);
    }

    [Fact]
    public async Task Aide_interrompue_pendant_le_verrouillage()
    {
        await using var s = new Scene().Start();
        await s.Connect();
        await s.Local.State(DesktopStatus.SecureUnavailable, "verrouillé");
        await s.Say(Locked);
        await s.Until(DesktopStatus.Locked);
        s.Stream!.Dispose();
        await s.Until(DesktopStatus.SecureUnavailable); // plus de bouton trompeur
        Assert.False(s.Link.Active);
    }

    [Fact]
    public async Task Une_demande_d_autorisation_reste_signalee()
    {
        await using var s = new Scene().Start();
        await s.Connect();
        await s.Local.State(DesktopStatus.SecureUnavailable, "demande Windows");
        await s.Until(DesktopStatus.SecureUnavailable);
        Assert.False(s.States.Last().CanUnlock);
    }

    [Fact, Trait("Category", "Bureau")]
    public async Task La_vraie_aide_ne_montre_rien_tant_que_l_ecran_n_est_pas_verrouille()
    {
        await using var s = new Scene().Start();
        var work = LockScreenHelper.WorkAsync(s.Link.Open(), Environment.ProcessId);
        await Wait.Until(() => s.Link.Active, "aide reliée");
        await s.Session.HandleAsync(MessageType.ViewSettings, Json.Write(new ViewSettings(null, QualityMode.Auto, 30)));
        await Task.Delay(1500);
        Assert.DoesNotContain(MessageType.VideoFrame, s.Sent);
        Assert.DoesNotContain(MessageType.ScreenInfo, s.Sent);
        s.Link.Close();
        Assert.Equal(0, await work.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task L_aide_refuse_un_canal_ouvert_par_un_autre_programme()
    {
        await using var link = new LockScreenLink(WindowsIdentity.GetCurrent().User);
        await Assert.ThrowsAsync<IOException>(() => LockScreenHelper.WorkAsync(link.Open(), Environment.ProcessId + 4));
        await Assert.ThrowsAsync<ArgumentException>(() => LockScreenHelper.WorkAsync(@"autre\canal", Environment.ProcessId));
    }

    [Fact]
    public async Task Seul_SYSTEM_peut_se_presenter_comme_l_aide()
    {
        await using var link = new LockScreenLink();
        await using var stream = new NamedPipeClientStream(".", link.Open(), PipeDirection.InOut, PipeOptions.Asynchronous);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stream.ConnectAsync(2000));
    }
}

public sealed class AutostartTests : IDisposable
{
    private const string Root = @"SOFTWARE\PerrScale.Tests";
    private readonly Autostart _start = new(Path.GetTempPath(), Root);
    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(Root, throwOnMissingSubKey: false);

    [Fact]
    public void Activer_puis_desactiver()
    {
        Assert.False(_start.Enabled);
        _start.Enabled = true;
        Assert.True(_start.Enabled);
        var command = (string)Registry.CurrentUser.OpenSubKey(Root + @"\Run")!.GetValue("PerrScale")!;
        Assert.StartsWith($"\"{Environment.ProcessPath}\" --hidden --data \"", command);
        _start.Enabled = false;
        Assert.False(_start.Enabled);
    }

    [Fact]
    public void Le_choix_du_gestionnaire_des_taches_est_respecte()
    {
        _start.Enabled = true;
        using (var k = Registry.CurrentUser.CreateSubKey(Root + @"\Explorer\StartupApproved\Run")) k.SetValue("PerrScale", new byte[] { 3, 0, 0, 0 });
        Assert.False(_start.Enabled);
        _start.Repair();
        Assert.False(_start.Enabled);
        _start.Enabled = true; // choix explicite dans PerrScale
        Assert.True(_start.Enabled);
    }

    [Fact]
    public void Programme_deplace_entree_reparee()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Root + @"\Run")) k.SetValue("PerrScale", "\"C:\\n-existe-plus\\PerrScale.exe\" --hidden");
        _start.Repair();
        Assert.True(_start.Enabled);
    }

    [Fact]
    public void Une_autre_copie_encore_presente_n_est_pas_remplacee()
    {
        var other = $"\"{Path.Combine(Environment.SystemDirectory, "cmd.exe")}\" --hidden";
        using (var k = Registry.CurrentUser.CreateSubKey(Root + @"\Run")) k.SetValue("PerrScale", other);
        _start.Repair();
        Assert.Equal(other, Registry.CurrentUser.OpenSubKey(Root + @"\Run")!.GetValue("PerrScale"));
    }
}

/// <summary>
/// Le parcours complet avec le vrai PerrScale.exe : copie protégée, service temporaire, processus SYSTEM, puis nettoyage.
/// Exige des droits d'administrateur : ne fait rien sinon. Les machines de publication GitHub les ont, donc chaque version y passe.
/// </summary>
[Trait("Category", "Administrateur")]
public class LockScreenSetupTests
{
    private static string AppPath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/PerrScale.App/bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net8.0-windows/win-x64/PerrScale.exe"));
    private static string[] Services => [.. System.ServiceProcess.ServiceController.GetServices().Select(s => s.ServiceName).Where(n => n.StartsWith("PerrScaleTemporaire_"))];

    [Fact]
    public async Task L_aide_temporaire_demarre_puis_disparait_sans_trace()
    {
        if (!ServiceInstaller.IsElevated) return;
        await using var link = new LockScreenLink();
        using var setup = System.Diagnostics.Process.Start(AppPath, [LockScreenHelper.SetupArgument, link.Open(), Environment.ProcessId.ToString()]);
        await Wait.Until(() => link.Active || setup.HasExited, "aide SYSTEM reliée", 90);
        Assert.True(link.Active);
        Assert.Single(Services);

        link.Close(); // PerrScale se ferme
        await setup.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(0, setup.ExitCode);
        Assert.Empty(Services);
        Assert.False(Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PerrScale temporaire")));
    }
}
