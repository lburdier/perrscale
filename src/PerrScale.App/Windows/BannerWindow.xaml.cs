using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using PerrScale.Service;

namespace PerrScale.App.Windows;

/// <summary>Indicateur permanent : visible tant qu'un appareil distant est connecté, et impossible à masquer par un réglage.</summary>
public partial class BannerWindow : Window
{
    [DllImport("user32")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32")] private static extern int SetWindowLongW(nint window, int index, int value);

    private readonly Action _disconnect;
    private bool _moved;

    public BannerWindow(Action disconnect)
    {
        _disconnect = disconnect;
        InitializeComponent();
        SizeChanged += (_, _) => Place();
        SourceInitialized += (_, _) =>
        {
            const int exStyle = -20, noActivate = 0x08000000, toolWindow = 0x80;
            var handle = new WindowInteropHelper(this).Handle;
            _ = SetWindowLongW(handle, exStyle, GetWindowLongW(handle, exStyle) | noActivate | toolWindow);
        };
        Closing += (_, e) => e.Cancel = !AllowClose;
    }

    public bool AllowClose { get; set; }

    public void SetPeers(IReadOnlyList<string> peers)
    {
        Label.Text = peers.Count == 1 ? $"{peers[0]} contrôle cet ordinateur" : $"{peers.Count} appareils connectés : {string.Join(", ", peers)}";
        Place();
    }

    private void Place()
    {
        if (_moved) return;
        Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - ActualWidth) / 2;
        Top = SystemParameters.WorkArea.Top;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) { _moved = true; DragMove(); }
    private void OnDisconnect(object sender, RoutedEventArgs e) => _disconnect();
}

public sealed class BannerIndicator(Dispatcher dispatcher) : ISessionIndicator
{
    private BannerWindow? _window;
    public event Action? DisconnectRequested;

    public void Show(IReadOnlyList<string> peers) => dispatcher.BeginInvoke(() =>
    {
        if (peers.Count == 0)
        {
            if (_window is { } w) { w.AllowClose = true; w.Close(); _window = null; }
            return;
        }
        if (_window is null)
        {
            _window = new BannerWindow(() => DisconnectRequested?.Invoke());
            _window.Show();
        }
        _window.SetPeers(peers);
    });
}
