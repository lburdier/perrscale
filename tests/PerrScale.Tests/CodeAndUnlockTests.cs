using PerrScale.Client;
using PerrScale.Core.Identity;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Core.Signaling;
using PerrScale.Desktop;

namespace PerrScale.Tests;

public class CodeTests
{
    [Theory]
    [InlineData("ABCD-2345", "ABCD-2345")]
    [InlineData(" abcd 2345 ", "ABCD-2345")]
    [InlineData("abcd2345", "ABCD-2345")]
    [InlineData("123 456 789 012", null)] // un identifiant
    [InlineData("ABCD-234", null)]
    [InlineData("ABCO-2345", null)] // O n'est jamais tiré
    [InlineData("ABCD_2345", null)]
    [InlineData(null, null)]
    public void Saisie_du_code(string? input, string? expected) => Assert.Equal(expected, AccessCode.Parse(input));

    private static async Task<string?> ResolveError(SignalingClient s, string code) =>
        (await Record.ExceptionAsync(() => s.ResolveCodeAsync(code, default)) as SignalingException)?.Message;

    private static Task Published(Lab lab, string code) => Wait.Until(() => ResolvedId(lab, code) == lab.HostIdentity.Id, "publication du code");
    private static string? ResolvedId(Lab lab, string code)
    {
        try { return lab.ClientSignaling.ResolveCodeAsync(code, default).GetAwaiter().GetResult(); } catch (SignalingException) { Thread.Sleep(200); return null; }
    }

    [Fact]
    public async Task Le_code_seul_suffit_et_ne_sert_qu_une_fois()
    {
        await using var lab = await Lab.StartAsync();
        var code = lab.Host.AccessCode!;
        await Published(lab, code);

        var s = lab.Session(new Prompt(code));
        s.Start();
        await Wait.Until(() => s.State == SessionState.Connected, "connexion par code");

        Assert.NotEqual(code, lab.Host.AccessCode);
        await Published(lab, lab.Host.AccessCode!);
        Assert.Contains("inconnu", await ResolveError(lab.ClientSignaling, code));

        // Même avec l'identifiant, l'ancien code est refusé.
        var again = lab.Session(new Prompt(code));
        again.Start();
        await Wait.Until(() => again.State == SessionState.Closed, "refus du code déjà utilisé");
    }

    [Fact]
    public async Task Le_code_disparait_avec_l_ordinateur_ou_sur_demande()
    {
        await using var lab = await Lab.StartAsync();
        var code = lab.Host.AccessCode!;
        await Published(lab, code);
        lab.Host.DisableAccessCode();
        await Wait.Until(() => ResolvedId(lab, code) is null, "retrait du code");

        lab.Host.RegenerateAccessCode();
        await Published(lab, lab.Host.AccessCode!);
        await lab.HostSignaling.DisposeAsync();
        await Wait.Until(() => ResolvedId(lab, lab.Host.AccessCode!) is null, "retrait à la déconnexion");
    }

    [Fact]
    public async Task Le_code_survit_a_une_reconnexion_au_serveur()
    {
        await using var lab = await Lab.StartAsync();
        await Published(lab, lab.Host.AccessCode!);
        var back = 0;
        lab.HostSignaling.ConnectionChanged += () => { if (lab.HostSignaling.IsConnected) Interlocked.Increment(ref back); };
        lab.HostSignaling.Reconnect();
        await Wait.Until(() => back > 0, "retour après la coupure");
        await Published(lab, lab.Host.AccessCode!);
    }

    [Fact]
    public async Task Essais_de_codes_plafonnes_par_le_serveur()
    {
        await using var lab = await Lab.StartAsync();
        string? last = null;
        for (var i = 0; i < 11; i++) last = await ResolveError(lab.ClientSignaling, "ZZZZ-ZZZZ");
        Assert.Contains("patientez", last);
    }

    [Fact]
    public async Task Un_doublon_fait_tirer_un_autre_code()
    {
        await using var lab = await Lab.StartAsync();
        var code = lab.Host.AccessCode!;
        await Published(lab, code);
        var other = lab.Signaling(DeviceIdentity.Create(), host: true);
        var taken = 0;
        other.CodeTaken += () => Interlocked.Increment(ref taken);
        await other.PublishCodeAsync(AccessCode.LookupKey(code));
        other.Start();
        await Wait.Until(() => taken > 0, "signalement du doublon");
        Assert.Equal(lab.HostIdentity.Id, await lab.ClientSignaling.ResolveCodeAsync(code, default)); // le premier garde le sien
    }

    [Fact]
    public async Task Changer_d_appareil_ne_donne_pas_d_essais_en_plus()
    {
        await using var lab = await Lab.StartAsync();
        var code = lab.Host.AccessCode!;
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(code, lab.Host.AccessCode);
            var identity = DeviceIdentity.Create();
            var signaling = lab.Signaling(identity, false);
            signaling.Start();
            var s = lab.Session(new Prompt("ZZZZ-ZZZZ"), signaling, identity);
            s.Start();
            await Wait.Until(() => s.State == SessionState.Closed, "refus");
        }
        await Wait.Until(() => lab.Host.AccessCode != code, "abandon du code après cinq erreurs");
    }

    [Fact]
    public async Task A_cote_du_service_seul_le_code_est_accepte()
    {
        await using var lab = await Lab.StartAsync(c => c with { UnattendedEnabled = true, UnattendedPassword = PasswordVerifier.Create("mot de passe permanent", 1000) });
        lab.Host.AttendedOnly = true;
        var refused = lab.Session(new Prompt("mot de passe permanent"));
        refused.Start();
        await Wait.Until(() => refused.State == SessionState.Closed, "refus du mot de passe permanent");

        var s = lab.Session(new Prompt(lab.Host.AccessCode));
        s.Start();
        await Wait.Until(() => s.State == SessionState.Connected, "connexion par code");
        Assert.True(s.Access!.Host!.OneTime);
        Assert.False(s.Access.CanEnroll);
    }
}

public class UnlockTests
{
    /// <summary>Écran de connexion simulé : s'ouvre quand le bon secret est validé.</summary>
    private sealed class Screen(string password, bool pin = false) : IUnlockTarget
    {
        public readonly List<string> Steps = [];
        private string _field = "x"; // reste d'une saisie précédente
        public bool Locked { get; set; } = true;
        public Action? OnPause { get; init; }
        public void Wake() { Steps.Add("réveil"); if (Locked) _field += " "; }
        public void Clear() { if (Locked) { Steps.Add("vide"); _field = ""; } }
        public void Type(string secret) { if (!Locked) return; Steps.Add("saisie"); _field += secret; if (pin && _field == password) Locked = false; }
        public void Submit() { if (!Locked) return; Steps.Add("valide"); if (_field == password) Locked = false; }
        public Task Pause(int milliseconds) { OnPause?.Invoke(); return Task.CompletedTask; }
    }

    [Fact]
    public async Task Bon_mot_de_passe()
    {
        var screen = new Screen("Été 2026!");
        Assert.Null(await UnlockSequence.RunAsync(screen, "Été 2026!"));
        Assert.Equal(["réveil", "réveil", "vide", "saisie", "valide"], screen.Steps);
    }

    [Fact]
    public async Task Code_pin_sans_touche_entree_envoyee_au_bureau_ouvert()
    {
        var screen = new Screen("1234", pin: true);
        Assert.Null(await UnlockSequence.RunAsync(screen, "1234"));
        Assert.DoesNotContain("valide", screen.Steps);
    }

    [Fact]
    public async Task Mauvais_mot_de_passe_essaye_une_seule_fois()
    {
        var screen = new Screen("bon");
        Assert.Contains("code PIN", await UnlockSequence.RunAsync(screen, "mauvais"));
        Assert.Single(screen.Steps, "valide");
    }

    [Fact]
    public async Task Rien_n_est_saisi_sur_un_bureau_ouvert()
    {
        var open = new Screen("bon") { Locked = false };
        Assert.Contains("pas verrouillé", await UnlockSequence.RunAsync(open, "bon"));
        Assert.Empty(open.Steps);

        // Déverrouillé par quelqu'un sur place pendant le réveil de l'écran.
        Screen? meanwhile = null;
        meanwhile = new Screen("bon") { OnPause = () => meanwhile!.Locked = false };
        Assert.Null(await UnlockSequence.RunAsync(meanwhile, "bon"));
        Assert.DoesNotContain("saisie", meanwhile.Steps);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ligne\nsuivante")]
    public async Task Secret_impossible_a_saisir(string secret) => Assert.NotNull(await UnlockSequence.RunAsync(new Screen(secret), secret));

    [Fact]
    public void Le_droit_de_controle_est_exige()
    {
        var body = Json.Write(new UnlockRequest("x"));
        Assert.True(PermissionGate.AllowsIncoming(MessageType.Unlock, body, SessionPermissions.ControlInput));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.Unlock, body, SessionPermissions.ViewScreen | SessionPermissions.Power));
    }

    [Fact]
    public async Task Le_journal_note_la_demande_sans_le_mot_de_passe()
    {
        await using var lab = await Lab.StartAsync();
        var s = lab.Session(new Prompt(lab.Host.AccessCode));
        s.Start();
        await Wait.Until(() => s.State == SessionState.Connected && !lab.Desktops.IsEmpty, "connexion");
        await s.UnlockAsync("secret-de-test");
        await Wait.Until(() => lab.Desktops.Single().Received.Any(r => r.Type == MessageType.Unlock), "demande reçue");
        var journal = string.Join('\n', Directory.GetFiles(lab.Dir).Where(f => f.Contains("journal")).Select(File.ReadAllText));
        Assert.Contains("verrouillage demand", journal);
        Assert.DoesNotContain("secret-de-test", journal);
    }

    [Fact, Trait("Category", "Bureau")]
    public void Session_ouverte_reconnue_comme_telle() => Assert.False(WindowsLock.IsActive());
}
