using System.Windows;
using System.Windows.Controls;

namespace PerrScale.App.Pages;

public partial class AccessPage : UserControl, IDisposable
{
    private readonly AppCore _core;

    public AccessPage(AppCore core)
    {
        _core = core;
        InitializeComponent();
        Panel.Bind(core.HostConfig, core.Settings.DeviceName, service: false);
        Fingerprint.Text = core.Identity.Fingerprint;
        core.Changed += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        ServiceCard.Visibility = _core.Service is null ? Visibility.Collapsed : Visibility.Visible;
        Panel.Visibility = _core.Service is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnConfigure(object sender, RoutedEventArgs e) => _core.OpenServiceSetup();

    public void Dispose()
    {
        _core.Changed -= Refresh;
        Panel.Dispose();
    }
}
