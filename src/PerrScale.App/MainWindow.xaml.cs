using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PerrScale.App.Pages;
using PerrScale.Core.Signaling;
using Forms = System.Windows.Forms;

namespace PerrScale.App;

public partial class MainWindow : Window
{
    private readonly AppCore _core;
    private readonly Forms.NotifyIcon _tray;
    private bool _quitting, _trayHintShown;

    public MainWindow(AppCore core)
    {
        _core = core;
        InitializeComponent();
        App.ThemeTitleBar(this);
        _core.Changed += Refresh;
        _core.Updates.Changed += RefreshUpdate;

        using var icon = Application.GetResourceStream(new Uri("pack://application:,,,/PerrScale;component/Assets/perrscale.ico"))!.Stream;
        _tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(icon, 16, 16), Text = "PerrScale", Visible = true, ContextMenuStrip = new Forms.ContextMenuStrip() };
        _tray.ContextMenuStrip.Items.Add("Ouvrir PerrScale", null, (_, _) => Reveal());
        _tray.ContextMenuStrip.Items.Add("Déconnecter toutes les sessions", null, (_, _) => _ = _core.Host.DisconnectAllAsync());
        _tray.ContextMenuStrip.Items.Add("Quitter (cet ordinateur ne sera plus joignable)", null, (_, _) => Quit());
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Reveal(); };
        Closing += OnClosing;
        Refresh();
    }

    public void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void Navigate(string page)
    {
        foreach (var item in Nav.Children.OfType<RadioButton>()) if ((string)item.Tag == page) item.IsChecked = true;
    }

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (Page is null && !IsInitialized) { Dispatcher.BeginInvoke(() => OnNavigate(sender, e)); return; }
        (Page!.Content as IDisposable)?.Dispose();
        Page.Content = ((RadioButton)sender).Tag switch
        {
            "computers" => new ComputersPage(_core),
            "access" => new AccessPage(_core),
            "journal" => new JournalPage(_core),
            "renders" => new RendersPage(_core),
            "health" => new HealthPage(_core),
            "settings" => new SettingsPage(_core),
            _ => (UserControl)new HomePage(_core, Navigate)
        };
        if (!SystemParameters.ClientAreaAnimation) return; // réglage Windows « effets d'animation »
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromSeconds(0.35);
        var shift = new TranslateTransform();
        Page.RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = ease });
        Page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
    }

    private void Refresh()
    {
        var (text, brush) = _core.Signaling switch
        {
            null => ("aucun serveur configuré", "Off"),
            { IsConnected: true } => ("connecté au serveur", "Good"),
            { LastError: { } error } => (error, "Bad"),
            _ => ("connexion au serveur…", "Warn")
        };
        ServerText.Text = text;
        ServerDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
        var computers = _core.Settings.Computers.Length;
        AutomationProperties.SetHelpText(NavComputers, computers == 0 ? "" : $"({computers})");
        var renders = _core.Renders.Items.Count(i => !i.Job.Status.Finished);
        AutomationProperties.SetHelpText(NavRenders, renders == 0 ? "" : $"({renders})");
        var sessions = _core.Host.Sessions.Count;
        SessionsText.Text = sessions switch { 0 => "", 1 => "1 session active ici", _ => $"{sessions} sessions actives ici" };
        _tray.Text = sessions == 0 ? "PerrScale" : $"PerrScale - {sessions} session(s) distante(s) active(s)";
    }

    private string? _postponed;

    private void RefreshUpdate()
    {
        var update = _core.Updates.Available;
        UpdateBar.Visibility = update is not null && update.Version != _postponed ? Visibility.Visible : Visibility.Collapsed;
        UpdateText.Text = _core.Updates.Message;
    }

    private void OnUpdateLater(object sender, RoutedEventArgs e) { _postponed = _core.Updates.Available?.Version; RefreshUpdate(); }

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        var sessions = _core.Host.Sessions.Count + Application.Current.Windows.OfType<Windows.ViewerWindow>().Count();
        if (sessions > 0 && !Windows.DialogWindow.Confirm(this, "Installer la mise à jour", "PerrScale va redémarrer : les sessions ouvertes seront coupées quelques secondes, puis à rouvrir.", "Installer")) return;
        UpdateNow.IsEnabled = false;
        await _core.Updates.InstallAsync();
        UpdateNow.IsEnabled = true;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_quitting) return;
        if (!_core.Settings.CloseToTray) { Quit(); return; }
        e.Cancel = true;
        Hide();
        if (_trayHintShown) return;
        _trayHintShown = true;
        _tray.ShowBalloonTip(5000, "PerrScale reste actif", "Cet ordinateur reste joignable. Pour arrêter complètement : clic droit sur l'icône, puis Quitter.", Forms.ToolTipIcon.Info);
    }

    public void Quit()
    {
        _quitting = true;
        _tray.Visible = false;
        _tray.Dispose();
        Application.Current.Shutdown();
    }
}
