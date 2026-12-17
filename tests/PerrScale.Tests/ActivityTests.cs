using PerrScale.Core.Monitoring;
using PerrScale.Core.Protocol;
using PerrScale.Core.Security;
using PerrScale.Desktop;
using Xunit.Abstractions;

namespace PerrScale.Tests;

/// <summary>Suivi du clavier et de la souris physiques.</summary>
public class ActivityTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 17, 14, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    [Fact]
    public void Les_utilisations_rapprochees_forment_une_periode()
    {
        var clock = new Clock();
        var log = new ActivityLog(clock);
        var start = clock.Now;
        Assert.Null(log.Report([]).Last);

        log.Record(InputKind.Mouse, "Souris A", false);
        clock.Now += TimeSpan.FromSeconds(40);
        log.Record(InputKind.Keyboard, "Clavier B", false);
        clock.Now += TimeSpan.FromMinutes(10);
        log.Record(InputKind.Mouse, "Souris A", false);
        clock.Now += TimeSpan.FromSeconds(5);
        log.Record(InputKind.Keyboard, null, true); // l'écran de verrouillage vient de s'afficher : période à part

        var report = Json.Read<ActivityReport>(Json.Write(log.Report([(InputKind.Mouse, "Souris A"), (InputKind.Mouse, "Souris C")])));
        Assert.Equal(4, log.Version);
        Assert.Equal(
        [
            new ActivityPeriod(start, start.AddSeconds(40), true, true, false),
            new ActivityPeriod(start.AddSeconds(640), start.AddSeconds(640), false, true, false),
            new ActivityPeriod(start.AddSeconds(645), start.AddSeconds(645), true, false, true)
        ], report.Periods);
        Assert.Equal(start.AddSeconds(645), report.Last);
        Assert.Equal(
        [
            new ActivityDevice(InputKind.Keyboard, "Clavier B", false, start.AddSeconds(40)),
            new ActivityDevice(InputKind.Mouse, "Souris A", true, start.AddSeconds(640)),
            new ActivityDevice(InputKind.Mouse, "Souris C", true, null)
        ], report.Devices);
    }

    [Fact]
    public void La_memoire_reste_bornee()
    {
        var clock = new Clock();
        var log = new ActivityLog(clock);
        for (var i = 0; i < 300; i++) { log.Record(InputKind.Mouse, null, false); clock.Now += TimeSpan.FromMinutes(5); }
        Assert.Equal(ActivityLog.MaxPeriods, log.Report([]).Periods.Length);
    }

    [Fact]
    public void Voir_l_activite_exige_le_droit_de_voir_l_ecran()
    {
        Assert.True(PermissionGate.AllowsIncoming(MessageType.ActivityRequest, [], SessionPermissions.ViewScreen));
        Assert.False(PermissionGate.AllowsIncoming(MessageType.ActivityRequest, [], SessionPermissions.FileRead | SessionPermissions.Clipboard));
    }

    [Fact]
    public void Les_durees_se_lisent_simplement()
    {
        var now = new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero);
        Assert.Equal("à l'instant", ActivityFormat.Ago(now.AddSeconds(-2), now));
        Assert.Equal("il y a 12 s", ActivityFormat.Ago(now.AddSeconds(-12), now));
        Assert.Equal("il y a 5 min", ActivityFormat.Ago(now.AddMinutes(-5), now));
        Assert.Equal("à 11:30", ActivityFormat.Ago(now.AddHours(-2.5), now));
        Assert.StartsWith("le 16 déc", ActivityFormat.Ago(now.AddDays(-1), now));
    }
}

[Collection("Entrées réelles"), Trait("Category", "Bureau")]
public class PhysicalInputTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Un_releve_part_a_la_connexion_avec_les_appareils_branches()
    {
        var first = new TaskCompletionSource<ActivityReport>();
        await using var session = new DesktopSession((_, type, body) => { if (type == MessageType.ActivityReport) first.TrySetResult(Json.Read<ActivityReport>(body.Span)); return default; });
        await session.HandleAsync(MessageType.ActivityRequest, ReadOnlyMemory<byte>.Empty);
        var report = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var d in report.Devices) output.WriteLine(d.ToString());
        Assert.All(report.Devices, d => Assert.NotEmpty(d.Name));
    }

    [Fact]
    public void Ce_que_PerrScale_rejoue_ne_compte_pas()
    {
        var used = new List<(InputKind, string?)>();
        using var physical = new PhysicalInput((kind, name) => { lock (used) used.Add((kind, name)); });
        using var injector = new InputInjector();
        var silent = false;
        for (var round = 0; round < 5 && !silent; round++) // quelqu'un peut vraiment taper pendant un essai : un seul silencieux suffit
        {
            lock (used) used.Clear();
            for (var i = 0; i < 20; i++) { injector.Press(() => true, 0x87 /* F24, sans effet */); Thread.Sleep(20); }
            Thread.Sleep(200);
            lock (used) silent = used.All(u => u.Item1 != InputKind.Keyboard);
        }
        Assert.True(silent);
    }
}
