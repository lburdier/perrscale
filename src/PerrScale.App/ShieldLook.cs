using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PerrScale.Core;

namespace PerrScale.App;

/// <summary>Fond de l'écran de verrouillage : l'image choisie par l'utilisateur, sinon celle de son bureau Windows.</summary>
public static class ShieldLook
{
    private const int MaxSide = 3840;
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfoW(uint action, uint size, StringBuilder text, uint save);

    /// <summary>Copie rangée avec les données de PerrScale : l'original peut être déplacé ou supprimé.</summary>
    private static string CustomPath(AppPaths paths) => Path.Combine(paths.Directory, "fond-verrou.jpg");
    public static bool HasCustom(AppPaths paths) => File.Exists(CustomPath(paths));
    public static string? Background(AppPaths paths) => HasCustom(paths) ? CustomPath(paths) : WindowsWallpaper();

    private static string? WindowsWallpaper()
    {
        const uint getWallpaper = 0x73;
        // La copie que Windows garde toujours dans un format lisible ; l'original peut avoir disparu.
        var copy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
        var original = new StringBuilder(1024);
        if (!SystemParametersInfoW(getWallpaper, (uint)original.Capacity, original, 0) || original.Length == 0) return null; // couleur unie
        return File.Exists(copy) ? copy : File.Exists(original.ToString()) ? original.ToString() : null;
    }

    /// <summary>Adopte une image. Renvoie un message si elle est illisible.</summary>
    public static string? Import(AppPaths paths, string file) => Save(file, CustomPath(paths), MaxSide);

    private static string ProjectFolder(AppPaths paths) => Path.Combine(paths.Directory, "projets");

    /// <summary>Copie l'image d'un projet de l'écran de verrouillage. Renvoie un message si elle est illisible.</summary>
    public static string? ImportProject(AppPaths paths, string file, out string? copy)
    {
        copy = Path.Combine(ProjectFolder(paths), $"{Guid.NewGuid():N}.jpg");
        var error = Save(file, copy, 1600);
        if (error is not null) copy = null;
        return error;
    }

    /// <summary>Supprime les images de projets qui ne servent plus, abandonnées ou retirées.</summary>
    public static void PruneProjects(AppPaths paths, IEnumerable<string?> used)
    {
        var folder = ProjectFolder(paths);
        if (!Directory.Exists(folder)) return;
        var kept = new HashSet<string>(used.OfType<string>().Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(folder, "*.jpg"))
            if (!kept.Contains(Path.GetFullPath(file)))
                try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string? Save(string file, string target, int maxSide)
    {
        try
        {
            using var input = File.OpenRead(file);
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var transform = new TransformGroup();
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(frame.PixelWidth, frame.PixelHeight));
            transform.Children.Add(new ScaleTransform(scale, scale));
            if (Rotation(frame) is var angle and not 0) transform.Children.Add(new RotateTransform(angle));
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(new TransformedBitmap(frame, transform)));
            using var output = new MemoryStream();
            encoder.Save(output);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            AtomicFile.WriteAllBytes(target, output.ToArray());
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or COMException or InvalidOperationException)
        {
            return "Cette image n'a pas pu être lue. Essayez un fichier JPEG ou PNG.";
        }
    }

    /// <summary>Les photos de téléphone sont souvent enregistrées couchées, avec leur orientation à part.</summary>
    private static double Rotation(BitmapFrame frame)
    {
        try { return (frame.Metadata as BitmapMetadata)?.GetQuery("System.Photo.Orientation") switch { (ushort)3 => 180, (ushort)6 => 90, (ushort)8 => 270, _ => 0 }; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or COMException) { return 0; }
    }

    public static void Reset(AppPaths paths)
    {
        try { File.Delete(CustomPath(paths)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Null si l'image manque ou ne se lit pas : l'écran de verrouillage s'affiche alors avec son fond de secours, jamais pas du tout.</summary>
    public static BitmapSource? Load(string? path, int width)
    {
        if (path is null) return null;
        try
        {
            using var input = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = width;
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or COMException or InvalidOperationException or OutOfMemoryException) { return null; }
    }

    // ---------------------------------------------------------------- compte Windows

    private static string? Sid { get { using var me = WindowsIdentity.GetCurrent(); return me.User?.Value; } }

    /// <summary>Nom affiché par Windows sur son écran de connexion, sinon le nom du compte.</summary>
    public static string AccountName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI");
            if (key?.GetValue("LastLoggedOnUserSID") as string == Sid && key?.GetValue("LastLoggedOnDisplayName") is string { Length: > 0 } name) return name;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return Environment.UserName;
    }

    public static BitmapSource? AccountPicture()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\{Sid}");
            return Load((key?.GetValue("Image240") ?? key?.GetValue("Image448") ?? key?.GetValue("Image96")) as string, 240);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }
}
