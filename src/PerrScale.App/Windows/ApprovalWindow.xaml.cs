using System.Windows;
using System.Windows.Threading;
using PerrScale.Core.Identity;
using PerrScale.Host;

namespace PerrScale.App.Windows;

public partial class ApprovalWindow : Window
{
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _remaining = 60;

    private ApprovalWindow(ApprovalKind kind, string peerId, string peerName)
    {
        InitializeComponent();
        App.ThemeTitleBar(this);
        var enroll = kind == ApprovalKind.Enrollment;
        Heading.Text = enroll ? "Faire confiance à cet appareil ?" : "Autoriser cette connexion ?";
        Detail.Text = enroll
            ? "Il pourra se connecter à cet ordinateur à tout moment, sans nouvelle demande, jusqu'à ce que vous révoquiez son accès."
            : "Il pourra voir votre écran et utiliser votre clavier et votre souris. Vous pourrez interrompre la session à tout instant.";
        AcceptButton.Content = enroll ? "faire confiance" : "autoriser";
        PeerName.Text = peerName;
        PeerId.Text = DeviceId.Format(peerId);
        Closed += (_, _) => { _timer.Stop(); _answer.TrySetResult(false); };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    private void Tick()
    {
        Countdown.Text = $"Refus automatique dans {_remaining} s";
        if (_remaining-- <= 0) Close();
    }

    public static Task<bool> AskAsync(ApprovalKind kind, string peerId, string peerName, CancellationToken ct)
    {
        var w = new ApprovalWindow(kind, peerId, peerName);
        ct.Register(() => w.Dispatcher.BeginInvoke(w.Close));
        w.Show();
        w.Activate();
        return w._answer.Task;
    }

    private void OnAccept(object sender, RoutedEventArgs e) { _answer.TrySetResult(true); Close(); }
    private void OnRefuse(object sender, RoutedEventArgs e) => Close();
}
