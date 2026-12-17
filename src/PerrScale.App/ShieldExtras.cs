using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PerrScale.Core.Protocol;

namespace PerrScale.App;

/// <summary>Projet présenté sur l'écran de verrouillage. Image : copie rangée avec les données de PerrScale.</summary>
public sealed record ShieldProject(string Title, string? Text = null, string? Image = null);

/// <summary>
/// Ce que l'écran de verrouillage montre en plus de l'heure. Tout y est lisible par n'importe qui devant l'écran :
/// rien n'est affiché tant que l'utilisateur ne l'a pas choisi.
/// </summary>
public sealed record ShieldExtras
{
    public const int MaxTasks = 8, MaxProjects = 12, TaskLength = 120, TitleLength = 60, TextLength = 240;

    /// <summary>Icônes des programmes ouverts dans la session.</summary>
    public bool ShowApps { get; init; }
    public bool ShowTasks { get; init; }
    public string[] Tasks { get; init; } = [];
    public bool ShowProjects { get; init; }
    public ShieldProject[] Projects { get; init; } = [];
    /// <summary>Durée d'affichage de chaque projet, en secondes.</summary>
    public int ProjectSeconds { get; init; } = 8;

    public bool Any => ShowApps || ShowTasks && Tasks.Length > 0 || ShowProjects && Projects.Length > 0;

    /// <summary>Bornes appliquées à l'enregistrement comme à la lecture : l'écran ne déborde jamais.</summary>
    public ShieldExtras Clean() => this with
    {
        Tasks = [.. (Tasks ?? []).Select(t => Cut(t, TaskLength)).Where(t => t.Length > 0).Take(MaxTasks)],
        Projects = [.. (Projects ?? []).Where(p => p is not null && (!string.IsNullOrWhiteSpace(p.Title) || p.Image is not null)).Take(MaxProjects)
            .Select(p => p with { Title = Cut(p.Title, TitleLength), Text = string.IsNullOrWhiteSpace(p.Text) ? null : Cut(p.Text, TextLength) })],
        ProjectSeconds = Math.Clamp(ProjectSeconds, 3, 120)
    };

    private static string Cut(string? text, int max)
    {
        var flat = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= max ? flat : flat[..(max - 1)].TrimEnd() + "…";
    }

    /// <summary>Écrit ce que l'écran de verrouillage lira à son démarrage. Null s'il n'y a rien à montrer. Le fichier est à supprimer une fois l'écran affiché.</summary>
    public static string? Hand(AppPaths paths, ShieldExtras extras)
    {
        extras = extras.Clean();
        if (!extras.Any) return null;
        try
        {
            Directory.CreateDirectory(paths.Directory);
            var path = Path.Combine(paths.Directory, $"verrou-{Guid.NewGuid():N}.json");
            File.WriteAllBytes(path, Json.Write(extras));
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // l'écran s'affiche quand même, sans eux
    }

    public static ShieldExtras? Read(string? path)
    {
        if (path is null) return null;
        try { return Json.Read<ShieldExtras>(File.ReadAllBytes(path)).Clean(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }
}

/// <summary>Icône d'un programme, en grand : l'écran de verrouillage est souvent affiché sur un écran à haute définition.</summary>
public static class AppIcon
{
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint PrivateExtractIconsW(string file, int index, int width, int height, nint[] icons, uint[]? ids, uint count, uint flags);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);

    /// <summary>Null si le programme n'a pas d'icône.</summary>
    public static ImageSource? Load(string path, int size = 96)
    {
        var icons = new nint[1];
        try
        {
            if (PrivateExtractIconsW(path, 0, size, size, icons, null, 1, 0) is 0 or uint.MaxValue || icons[0] == 0) return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is ExternalException or ArgumentException) { return null; }
        finally { if (icons[0] != 0) DestroyIcon(icons[0]); }
    }
}
