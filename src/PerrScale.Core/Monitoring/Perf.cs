namespace PerrScale.Core.Monitoring;

/// <param name="Active">Part du temps où le disque travaille, de 0 à 100.</param>
public sealed record PerfDisk(string Name, double Active, double ReadBytes, double WriteBytes);

/// <summary>Débits en bits par seconde.</summary>
public sealed record PerfNetwork(string Name, string Description, double ReceiveBits, double SendBits);

/// <param name="Percent">Moteur le plus chargé de la carte, comme le Gestionnaire des tâches.</param>
/// <param name="Temperature">En degrés Celsius ; absente si le pilote ne la donne pas.</param>
public sealed record PerfGpu(string Name, double Percent, double Render, double Copy, double Encode, double Decode,
    long DedicatedUsed, long DedicatedTotal, long SharedUsed, long SharedTotal, double? Temperature);

/// <summary>Un relevé des performances, pris chaque seconde tant que quelqu'un regarde. Lecture seule, sans droit d'administrateur.</summary>
public sealed record PerfSample(DateTimeOffset Time, string Computer, string Cpu, int Threads, double CpuPercent, double? CpuGhz, int Processes, TimeSpan Uptime,
    long MemoryUsed, long MemoryTotal, PerfDisk[] Disks, PerfNetwork[] Networks, PerfGpu[] Gpus);

/// <summary>Écriture des grandeurs, à la française.</summary>
public static class PerfFormat
{
    private static readonly System.Globalization.CultureInfo French = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");

    public static string Percent(double value) => Math.Round(Math.Clamp(value, 0, 100)).ToString("0", French) + " %";

    /// <summary>Taille en octets : « 9,4 Go ».</summary>
    public static string Bytes(double bytes) => Scaled(bytes, 1024, ["o", "Ko", "Mo", "Go", "To"]);

    /// <summary>Débit en bits par seconde : « 1,1 Mbit/s ».</summary>
    public static string Bits(double bits) => Scaled(bits, 1000, ["bit/s", "kbit/s", "Mbit/s", "Gbit/s"]);

    public static string Rate(double bytes) => Bytes(bytes) + "/s";

    private static string Scaled(double value, double step, string[] units)
    {
        value = Math.Max(0, value);
        var unit = 0;
        while (value >= step && unit < units.Length - 1) { value /= step; unit++; }
        return value.ToString(unit == 0 || value >= 100 ? "0" : "0.0", French) + " " + units[unit];
    }

    public static string Duration(TimeSpan time) => time.TotalDays >= 1 ? $"{(int)time.TotalDays} j {time.Hours} h {time.Minutes:00}" : $"{time.Hours} h {time.Minutes:00}";

    /// <summary>Plafond lisible pour un graphique dont l'échelle suit les valeurs : 1, 2 ou 5 fois une puissance de dix.</summary>
    public static double Ceiling(double max, double floor)
    {
        max = Math.Max(max, floor);
        var power = Math.Pow(10, Math.Floor(Math.Log10(max)));
        foreach (var m in (double[])[1, 2, 5, 10]) if (m * power >= max) return m * power;
        return 10 * power;
    }
}
