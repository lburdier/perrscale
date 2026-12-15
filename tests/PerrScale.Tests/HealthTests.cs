using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Desktop;
using Xunit.Abstractions;

namespace PerrScale.Tests;

public class HealthTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static PowerEvent E(double hours, PowerEventKind kind, string? cause = null) => new(T0.AddHours(hours), kind, cause);
    private static StateSpan[] Line(params PowerEvent[] events) => Uptime.Timeline(events, T0, T0.AddHours(24));

    [Fact]
    public void Arret_puis_demarrage_avec_sa_cause()
    {
        var spans = Line(E(8, PowerEventKind.StopRequested, "mise à jour de Windows"), E(8.01, PowerEventKind.Stopped), E(10, PowerEventKind.Started));
        Assert.Equal([MachineState.On, MachineState.Off, MachineState.On], spans.Select(s => s.State));
        Assert.Equal("mise à jour de Windows", spans[1].Cause);
        Assert.False(spans[1].Unexpected);
        Assert.Equal(T0, spans[0].From);
        Assert.Equal(T0.AddHours(24), spans[^1].To);
        var s = Uptime.Summarize(spans);
        Assert.Equal((1, 0, 0), (s.Stops, s.Unexpected, s.Sleeps));
        Assert.InRange(s.OnShare, 0.91, 0.92);
    }

    [Fact]
    public void Coupure_brutale_signalee()
    {
        var spans = Line(E(5, PowerEventKind.Crashed, "coupure"), E(6, PowerEventKind.Started));
        Assert.True(spans.Single(s => s.State == MachineState.Off).Unexpected);
        // Redémarrage sans aucune trace d'arrêt : c'en est une aussi.
        Assert.Equal(1, Uptime.Summarize(Line(E(1, PowerEventKind.Woke), E(6, PowerEventKind.Started))).Unexpected);
    }

    [Fact]
    public void Veille_et_demarrage_rapide_distingues()
    {
        Assert.Equal(MachineState.Sleeping, Line(E(5, PowerEventKind.Slept), E(6, PowerEventKind.Woke))[1].State);
        var fast = Line(E(5, PowerEventKind.StopRequested, "demandé par l'utilisateur"), E(5.01, PowerEventKind.Slept), E(6, PowerEventKind.Woke), E(6.001, PowerEventKind.Woke));
        Assert.Equal([MachineState.On, MachineState.Off, MachineState.On], fast.Select(s => s.State));
        // Arrêt annulé, puis veille bien plus tard : reste une veille.
        Assert.Equal(MachineState.Sleeping, Line(E(1, PowerEventKind.StopRequested, "x"), E(5, PowerEventKind.Slept), E(6, PowerEventKind.Woke))[1].State);
    }

    [Fact]
    public void Evenements_anterieurs_a_la_periode_pris_en_compte()
    {
        var spans = Uptime.Timeline([E(-10, PowerEventKind.Stopped), E(3, PowerEventKind.Started)], T0, T0.AddHours(24));
        Assert.Equal((MachineState.Off, T0), (spans[0].State, spans[0].From));
        Assert.Equal(MachineState.On, Assert.Single(Line()).State);
    }

    [Fact]
    public void Heure_reelle_de_la_coupure_lue_dans_le_journal() => Assert.Equal(new DateTimeOffset(2026, 11, 12, 16, 19, 53, TimeSpan.Zero),
        HealthProbe.CrashTime("<Event><EventData><Data>17:19:53</Data><Binary>EA070B0004000C001100130035000702EA070B0004000C0010001300350007023C0000003C000000000000000000000000000000000000000000000000000000</Binary></EventData></Event>"));

    [Theory]
    [InlineData(@"C:\WINDOWS\uus\AMD64\MoUsoCoreWorker.exe (PC)", "mise à jour de Windows")]
    [InlineData(@"C:\Windows\Explorer.EXE (PC)", "demandé par l'utilisateur")]
    [InlineData(@"C:\Outils\Truc.exe (PC)", "demandé par Truc")]
    public void Cause_de_l_arret_en_clair(string process, string expected) => Assert.Equal(expected, HealthProbe.DescribeRequest($"<Event><EventData><Data>{process}</Data></EventData></Event>"));

    [Fact]
    public async Task Releve_reel_de_cette_machine()
    {
        var r = await HealthProbe.ReadAsync();
        Assert.InRange(r.CpuPercent, 0, 100);
        Assert.InRange(r.MemoryUsed, 1, r.MemoryTotal);
        Assert.NotEmpty(r.Disks);
        Assert.True(r.BootTime < r.Time);
        var spans = Uptime.Timeline(r.Events, r.HistoryFrom, r.Time);
        Assert.Equal(MachineState.On, spans[^1].State); // la machine qui répond est allumée
        Assert.Equal(r.Events.Length, Json.Read<HealthReport>(Json.Write(r)).Events.Length);
        output.WriteLine($"{r.Events.Length} événements depuis {r.HistoryFrom:d} ; {Uptime.Summarize(spans)} ; batterie {r.Battery}");
        foreach (var s in spans.Where(s => s.State != MachineState.On).TakeLast(8)) output.WriteLine($"{s.From.LocalDateTime:g} {s.State} {s.Length} {s.Cause}");
    }

    [Fact]
    public void Releve_soumis_au_droit_de_voir()
    {
        Assert.True(PermissionGate.AllowsIncoming(MessageType.HealthRequest, default, SessionPermissions.ViewScreen));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.HealthRequest, default, SessionPermissions.FileRead));
    }
}
