namespace PerrScale.Core.Monitoring;

/// <summary>Le pavé tactile, l'écran tactile et le stylet comptent comme une souris.</summary>
public enum InputKind { Keyboard, Mouse }

/// <summary>Un clavier ou une souris de l'ordinateur, et sa dernière utilisation depuis le début du suivi.</summary>
public sealed record ActivityDevice(InputKind Kind, string Name, bool Connected, DateTimeOffset? LastUsed);

/// <summary>Une période d'utilisation sur place, sans pause de plus d'une minute.</summary>
/// <param name="Shielded">L'écran de verrouillage PerrScale était affiché : quelqu'un a essayé de se servir de l'ordinateur.</param>
public sealed record ActivityPeriod(DateTimeOffset From, DateTimeOffset To, bool Keyboard, bool Mouse, bool Shielded);

/// <summary>Utilisation du clavier et de la souris physiques : quand et lequel, jamais quelles touches ni quels clics.</summary>
/// <param name="Since">Début du suivi : avant, rien n'est connu.</param>
public sealed record ActivityReport(DateTimeOffset Now, DateTimeOffset Since, DateTimeOffset? Keyboard, DateTimeOffset? Mouse, ActivityDevice[] Devices, ActivityPeriod[] Periods)
{
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? Last => Keyboard is null || Mouse > Keyboard ? Mouse : Keyboard;
}

/// <summary>Regroupe les utilisations en périodes. En mémoire seulement : tout est oublié à la fermeture de PerrScale.</summary>
public sealed class ActivityLog(TimeProvider? clock = null)
{
    public const int MaxPeriods = 100;
    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly DateTimeOffset _since = (clock ?? TimeProvider.System).GetLocalNow();
    private readonly object _gate = new();
    private readonly List<ActivityPeriod> _periods = [];
    private readonly Dictionary<(InputKind, string), DateTimeOffset> _devices = [];
    private DateTimeOffset? _keyboard, _mouse;
    private int _version;

    /// <summary>Change à chaque utilisation : évite de renvoyer un relevé identique.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <param name="device">Nom de l'appareil ; null s'il n'est pas connu.</param>
    public void Record(InputKind kind, string? device, bool shielded)
    {
        var now = _clock.GetLocalNow();
        lock (_gate)
        {
            if (kind == InputKind.Keyboard) _keyboard = now; else _mouse = now;
            if (device is not null) _devices[(kind, device)] = now;
            var (keyboard, mouse) = (kind == InputKind.Keyboard, kind == InputKind.Mouse);
            if (_periods.Count > 0 && _periods[^1] is var last && last.Shielded == shielded && now - last.To <= Pause)
                _periods[^1] = last with { To = now, Keyboard = last.Keyboard || keyboard, Mouse = last.Mouse || mouse };
            else _periods.Add(new ActivityPeriod(now, now, keyboard, mouse, shielded));
            if (_periods.Count > MaxPeriods) _periods.RemoveAt(0);
        }
        Interlocked.Increment(ref _version);
    }

    /// <param name="connected">Claviers et souris branchés en ce moment.</param>
    public ActivityReport Report(IEnumerable<(InputKind Kind, string Name)> connected)
    {
        lock (_gate)
        {
            var present = connected.ToHashSet();
            var devices = present.Union(_devices.Keys).Select(d => new ActivityDevice(d.Item1, d.Item2, present.Contains(d), _devices.TryGetValue(d, out var used) ? used : null))
                .OrderBy(d => d.Kind).ThenByDescending(d => d.LastUsed).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            return new ActivityReport(_clock.GetLocalNow(), _since, _keyboard, _mouse, devices, [.. _periods]);
        }
    }
}

public static class ActivityFormat
{
    private static readonly System.Globalization.CultureInfo French = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>« à l'instant », « il y a 12 s », « il y a 5 min », puis l'heure, puis le jour et l'heure.</summary>
    public static string Ago(DateTimeOffset time, DateTimeOffset now)
    {
        var elapsed = now - time;
        if (elapsed < TimeSpan.FromSeconds(5)) return "à l'instant";
        if (elapsed < TimeSpan.FromMinutes(1)) return $"il y a {(int)elapsed.TotalSeconds} s";
        if (elapsed < TimeSpan.FromHours(1)) return $"il y a {(int)elapsed.TotalMinutes} min";
        return time.Date == now.Date ? "à " + time.ToString("HH:mm", French) : "le " + time.ToString("d MMM à HH:mm", French);
    }

    public static string What(bool keyboard, bool mouse) => keyboard && mouse ? "clavier et souris" : keyboard ? "clavier" : "souris";

    public static string Period(ActivityPeriod p)
    {
        var day = p.From.ToString("d MMM", French);
        return (int)(p.To - p.From).TotalMinutes == 0 ? $"{day}, {p.From.ToString("HH:mm", French)}" : $"{day}, de {p.From.ToString("HH:mm", French)} à {p.To.ToString("HH:mm", French)}";
    }
}
