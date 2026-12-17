using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Desktop;
using Xunit.Abstractions;

namespace PerrScale.Tests;

/// <summary>État allumé ou éteint des moniteurs de l'ordinateur distant.</summary>
public class ScreenPowerTests
{
    [Theory]
    [InlineData(1u, ScreenState.On)]
    [InlineData(2u, ScreenState.Standby)]
    [InlineData(3u, ScreenState.Standby)]
    [InlineData(4u, ScreenState.Off)]
    [InlineData(5u, ScreenState.Off)]
    [InlineData(0x0101u, ScreenState.On)] // certains modèles remplissent aussi l'octet de poids fort
    [InlineData(0u, ScreenState.Unknown)]
    [InlineData(null, ScreenState.Unknown)]
    public void La_reponse_du_moniteur_donne_son_etat(uint? mode, ScreenState expected) =>
        Assert.Equal(expected, new ScreenPowerTracker().Read("a", mode, windowsOff: false));

    [Fact]
    public void Un_moniteur_qui_se_tait_apres_avoir_repondu_est_probablement_eteint()
    {
        var tracker = new ScreenPowerTracker();
        Assert.Equal(ScreenState.On, tracker.Read("a", 1, false));
        Assert.Equal(ScreenState.On, tracker.Read("a", null, false)); // une réponse perdue ne suffit pas
        Assert.Equal(ScreenState.Silent, tracker.Read("a", null, false));
        Assert.Equal(ScreenState.Unknown, tracker.Read("b", null, false)); // un autre, qui n'a jamais répondu
        Assert.Equal(ScreenState.On, tracker.Read("a", 1, false));
        Assert.Equal(ScreenState.On, tracker.Read("a", null, false));
        Assert.Equal(ScreenState.Off, tracker.Read("a", 4, false));
        Assert.Equal(ScreenState.Off, tracker.Read("a", null, false));
        Assert.Equal(ScreenState.Off, tracker.Read("a", null, false)); // on le sait éteint : son silence n'apprend rien
    }

    [Fact]
    public void Quand_Windows_coupe_l_affichage_tous_les_moniteurs_sont_en_veille()
    {
        var tracker = new ScreenPowerTracker();
        Assert.Equal(ScreenState.On, tracker.Read("a", 1, false));
        for (var i = 0; i < 5; i++) Assert.Equal(ScreenState.Standby, tracker.Read("a", null, true));
        Assert.Equal(ScreenState.Off, tracker.Read("a", 5, true));
        Assert.Equal(ScreenState.On, tracker.Read("a", null, false)); // au réveil, il a le temps de répondre
    }

    [Fact]
    public void Le_resume_s_accorde()
    {
        Assert.Equal("écran allumé", ScreenPowerFormat.Summary([ScreenState.On]));
        Assert.Equal("écran : état inconnu", ScreenPowerFormat.Summary([ScreenState.Unknown]));
        Assert.Equal("écrans allumés", ScreenPowerFormat.Summary([ScreenState.On, ScreenState.On]));
        Assert.Equal("écrans en veille", ScreenPowerFormat.Summary([ScreenState.Standby, ScreenState.Standby]));
        Assert.Equal("écrans : état inconnu", ScreenPowerFormat.Summary([ScreenState.Unknown, ScreenState.Unknown]));
        Assert.Equal("écrans : 1 allumé, 2 éteints, 1 inconnu", ScreenPowerFormat.Summary([ScreenState.Off, ScreenState.Unknown, ScreenState.On, ScreenState.Off]));
    }

    [Fact]
    public void Voir_l_etat_des_moniteurs_exige_le_droit_de_voir_l_ecran()
    {
        Assert.True(PermissionGate.AllowsIncoming(MessageType.ScreenPowerRequest, [], SessionPermissions.ViewScreen));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.ScreenPowerRequest, [], SessionPermissions.ControlInput | SessionPermissions.Clipboard));
    }

    [Fact]
    public void Eteindre_un_moniteur_exige_le_droit_clavier_et_souris()
    {
        var body = Json.Write(new ScreenPowerCommand(@"\\.\DISPLAY1", false));
        Assert.True(PermissionGate.AllowsIncoming(MessageType.ScreenPowerSet, body, SessionPermissions.ControlInput));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.ScreenPowerSet, body, SessionPermissions.ViewScreen | SessionPermissions.Power | SessionPermissions.Clipboard));
        Assert.Equal(new ScreenPowerCommand(null, true), Json.Read<ScreenPowerCommand>(Json.Write(new ScreenPowerCommand(null, true))));
    }
}

[Trait("Category", "Bureau")]
public class ScreenPowerProbeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Les_vrais_moniteurs_sont_releves_sous_le_nom_de_leur_ecran()
    {
        var first = new TaskCompletionSource<ScreenPowerReport>();
        await using var session = new DesktopSession((_, type, body) => { if (type == MessageType.ScreenPowerReport) first.TrySetResult(Json.Read<ScreenPowerReport>(body.Span)); return default; });
        await session.HandleAsync(MessageType.ScreenPowerRequest, ReadOnlyMemory<byte>.Empty);
        var report = await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var s in report.Screens) output.WriteLine(s.ToString());
        Assert.Equal(Monitors.Enumerate().Select(m => m.Name), report.Screens.Select(s => s.Name));
    }

    /// <summary>Seulement « allumer » des moniteurs déjà allumés : l'essai ne change rien à ce que voit la personne devant l'écran.</summary>
    [Fact]
    public async Task Rallumer_un_moniteur_allume_passe_par_son_cable()
    {
        var report = await Task.Run(() => { using var probe = new ScreenPowerProbe(); return probe.Read(); });
        var on = report.Screens.Where(s => s.State == ScreenState.On).ToArray();
        output.WriteLine(string.Join(", ", report.Screens.Select(s => s.ToString())));
        Assert.Contains("n'existe plus", ScreenPowerProbe.Set(@"\\.\DISPLAY99", true));
        if (on.Length == 0) { output.WriteLine("aucun moniteur ne répond par son câble ici"); return; }

        var answers = new List<ScreenPowerCommandResult>();
        await using var session = new DesktopSession((_, type, body) => { if (type == MessageType.ScreenPowerSetResult) lock (answers) answers.Add(Json.Read<ScreenPowerCommandResult>(body.Span)); return default; });
        await session.HandleAsync(MessageType.ScreenPowerRequest, ReadOnlyMemory<byte>.Empty); // en même temps que la surveillance : les commandes passent par son fil
        foreach (var s in on) await session.HandleAsync(MessageType.ScreenPowerSet, Json.Write(new ScreenPowerCommand(s.Name, true)));
        Assert.Equal(on.Length, answers.Count);
        Assert.All(answers, a => Assert.Null(a.Error));
    }
}

[Trait("Category", "Bureau")]
public class OpenAppsTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Un_programme_ouvert_est_vu_d_ici_comme_depuis_un_autre_bureau()
    {
        using var app = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(@"C:\Windows\System32\charmap.exe") { UseShellExecute = false })!;
        try
        {
            static bool Listed(OpenApp[] apps) => apps.Any(a => a.Path.EndsWith(@"\charmap.exe", StringComparison.OrdinalIgnoreCase));
            OpenApp[] here = [];
            for (var i = 0; i < 50 && !Listed(here = OpenApps.List(max: 100)); i++) await Task.Delay(100);
            foreach (var a in here) output.WriteLine($"{a.Name} — {a.Path}");
            Assert.True(Listed(here));
            Assert.True(Listed(OpenApps.List("Default", max: 100))); // comme l'écran de verrouillage, depuis son propre bureau
            Assert.DoesNotContain(here, a => a.Path.EndsWith(@"\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(here.Length, here.Select(a => a.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.True(OpenApps.List(max: 2).Length <= 2);
        }
        finally { try { app.Kill(); } catch (InvalidOperationException) { } }
    }
}
