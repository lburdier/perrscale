namespace PerrScale.Core.Monitoring;

public enum PowerEventKind
{
    Started, Stopped,
    /// <summary>Coupure sans arrêt propre : panne de courant, plantage, bouton maintenu.</summary>
    Crashed,
    Slept, Woke,
    /// <summary>Annonce d'un arrêt ou d'un redémarrage, avec le programme qui l'a demandé.</summary>
    StopRequested
}

public sealed record PowerEvent(DateTimeOffset Time, PowerEventKind Kind, string? Cause = null);

public enum MachineState { Unknown, On, Sleeping, Off }

/// <param name="Cause">Pour un arrêt : ce qui l'a provoqué, quand Windows l'a noté.</param>
public sealed record StateSpan(DateTimeOffset From, DateTimeOffset To, MachineState State, string? Cause = null, bool Unexpected = false)
{
    public TimeSpan Length => To - From;
}

public sealed record UptimeSummary(double OnShare, int Stops, int Unexpected, int Sleeps, TimeSpan LongestRun);

public sealed record BatteryInfo(int Percent, bool PluggedIn, TimeSpan? Remaining);
public sealed record DiskInfo(string Name, long Free, long Total);

/// <summary>État d'un ordinateur à un instant donné et historique de ses arrêts, tiré du journal de Windows.</summary>
public sealed record HealthReport(string Computer, DateTimeOffset Time, DateTimeOffset BootTime, DateTimeOffset HistoryFrom, PowerEvent[] Events, BatteryInfo? Battery, int CpuPercent, long MemoryUsed, long MemoryTotal, DiskInfo[] Disks);

public static class Uptime
{
    /// <summary>Au-delà, une annonce d'arrêt ne concerne plus l'arrêt suivant (arrêt annulé).</summary>
    private static readonly TimeSpan RequestValidity = TimeSpan.FromMinutes(15);

    /// <summary>Transforme les événements en périodes continues entre <paramref name="from"/> et <paramref name="to"/>, moment où la machine tournait.</summary>
    public static StateSpan[] Timeline(IEnumerable<PowerEvent> events, DateTimeOffset from, DateTimeOffset to)
    {
        var spans = new List<StateSpan>();
        var state = MachineState.Unknown;
        var since = DateTimeOffset.MinValue;
        string? cause = null;
        var unexpected = false;
        PowerEvent? request = null;

        void Change(DateTimeOffset at, MachineState next, string? nextCause = null, bool nextUnexpected = false)
        {
            spans.Add(new(since, at, state, cause, unexpected));
            (state, since, cause, unexpected) = (next, at, nextCause, nextUnexpected);
        }

        foreach (var e in events.Where(e => e.Time <= to).OrderBy(e => e.Time))
        {
            // Avant le premier événement, l'état se déduit de ce qu'il suppose : on ne s'endort que si l'on est allumé.
            if (state == MachineState.Unknown && since == DateTimeOffset.MinValue)
                state = e.Kind switch { PowerEventKind.Started => MachineState.Unknown, PowerEventKind.Woke => MachineState.Sleeping, _ => MachineState.On };
            var asked = request is { } r && e.Time - r.Time < RequestValidity ? r.Cause : null;
            switch (e.Kind)
            {
                case PowerEventKind.StopRequested: request = e; break;
                case PowerEventKind.Stopped when state != MachineState.Off: Change(e.Time, MachineState.Off, asked); break;
                case PowerEventKind.Crashed when state != MachineState.Off: Change(e.Time, MachineState.Off, e.Cause, true); break;
                // Avec le démarrage rapide, Windows « éteint » en s'hibernant : précédé d'une demande d'arrêt, c'en est un.
                case PowerEventKind.Slept when state is MachineState.On or MachineState.Unknown:
                    Change(e.Time, asked is null ? MachineState.Sleeping : MachineState.Off, asked);
                    break;
                case PowerEventKind.Started:
                    if (state == MachineState.On) Change(e.Time, MachineState.Off, "arrêt non enregistré par Windows", true);
                    Change(e.Time, MachineState.On);
                    request = null;
                    break;
                case PowerEventKind.Woke when state != MachineState.On: Change(e.Time, MachineState.On); request = null; break;
            }
        }
        // Le rapport est produit par une machine en marche.
        if (state != MachineState.On && spans.Count == 0) state = MachineState.On;
        spans.Add(new(since, to, state, cause, unexpected));
        return [.. spans.Where(s => s.To >= from).Select(s => s.From < from ? s with { From = from } : s)];
    }

    public static UptimeSummary Summarize(IReadOnlyCollection<StateSpan> spans)
    {
        double Total(Func<StateSpan, bool> f) => spans.Where(f).Sum(s => s.Length.TotalSeconds);
        var known = Total(s => s.State != MachineState.Unknown);
        return new(known == 0 ? 0 : Total(s => s.State == MachineState.On) / known,
            spans.Count(s => s.State == MachineState.Off), spans.Count(s => s is { State: MachineState.Off, Unexpected: true }), spans.Count(s => s.State == MachineState.Sleeping),
            spans.Where(s => s.State == MachineState.On).Select(s => s.Length).DefaultIfEmpty().Max());
    }
}
