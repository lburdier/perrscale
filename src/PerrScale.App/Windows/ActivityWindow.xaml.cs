using System.Windows;
using System.Windows.Threading;
using PerrScale.Core.Monitoring;

namespace PerrScale.App.Windows;

/// <summary>Utilisation du clavier et de la souris physiques d'un ordinateur : quand et lesquels, jamais ce qui a été tapé.</summary>
public partial class ActivityWindow : Window
{
    private readonly Func<ActivityReport?> _read;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <param name="read">Donne le dernier relevé ; relu chaque seconde, pour que les durées avancent.</param>
    public ActivityWindow(string computer, Func<ActivityReport?> read)
    {
        _read = read;
        InitializeComponent();
        App.ThemeTitleBar(this);
        Title = $"Activité sur place - {computer}";
        _refresh.Tick += (_, _) => Refresh(computer);
        Closed += (_, _) => _refresh.Stop();
        Refresh(computer);
        _refresh.Start();
    }

    private void Refresh(string computer)
    {
        if (_read() is not { } r) return;
        Intro.Text = $"Utilisation du clavier et de la souris branchés à {computer}, depuis l'ouverture de PerrScale ({ActivityFormat.Ago(r.Since, r.Now)}). "
            + "Ce qui est commandé à distance n'est pas compté. PerrScale ne relève ni les touches ni les clics. L'activité sur l'écran de connexion de Windows n'est pas visible.";
        string Last(DateTimeOffset? t) => t is { } time ? ActivityFormat.Ago(time, r.Now) : "pas utilisé";
        (KeyboardText.Text, MouseText.Text) = (Last(r.Keyboard), Last(r.Mouse));
        NoPeriod.Visibility = r.Periods.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Periods.ItemsSource = r.Periods.Reverse().Select(p => new { When = ActivityFormat.Period(p), What = ActivityFormat.What(p.Keyboard, p.Mouse) + (p.Shielded ? ", écran verrouillé" : "") }).ToList();
        Devices.ItemsSource = r.Devices.Select(d => new { d.Name, Used = !d.Connected ? "débranché" : Last(d.LastUsed) }).ToList();
    }
}
