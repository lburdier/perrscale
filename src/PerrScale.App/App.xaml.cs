using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace PerrScale.App;

public enum ThemeChoice { System, Light, Dark }

public partial class App : Application
{
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);
    private static bool _dark = true;

    public static void ApplyTheme(ThemeChoice choice)
    {
        _dark = choice switch
        {
            ThemeChoice.Dark => true,
            ThemeChoice.Light => false,
            _ => Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is not 1
        };
        Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"pack://application:,,,/PerrScale;component/Themes/{(_dark ? "Dark" : "Light")}.xaml") };
        foreach (Window w in Current.Windows) ThemeTitleBar(w);
    }

    /// <summary>Accorde la barre de titre Windows au thème.</summary>
    public static void ThemeTitleBar(Window w)
    {
        var handle = new WindowInteropHelper(w).Handle;
        if (handle == 0) { w.SourceInitialized += (_, _) => ThemeTitleBar(w); return; }
        const int immersiveDarkMode = 20;
        _ = DwmSetWindowAttribute(handle, immersiveDarkMode, _dark ? 1 : 0, sizeof(int));
        // Windows 11 : barre de titre de la couleur exacte du fond (0x00BBVVRR). Ignoré par Windows 10.
        const int captionColor = 35;
        var bg = ((SolidColorBrush)Brush("Bg")).Color;
        _ = DwmSetWindowAttribute(handle, captionColor, bg.R | bg.G << 8 | bg.B << 16, sizeof(int));
    }

    public static Brush Brush(string key) => (Brush)Current.Resources[key];
}
