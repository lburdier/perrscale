using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using PerrScale.App.Windows;
using PerrScale.Core.Identity;
using PerrScale.Core.Security;
using PerrScale.Host;
using QRCoder;

namespace PerrScale.App.Pages;

/// <summary>Réglages d'accès d'un hôte : utilisé pour le mode portable et, en administrateur, pour le service.</summary>
public partial class SecurityPanel : UserControl, IDisposable
{
    public const int MinPassword = 10;
    private HostConfigStore? _store;
    private string _account = "";
    private byte[]? _pendingSecret;
    private bool _loading;

    public SecurityPanel() => InitializeComponent();

    public void Bind(HostConfigStore store, string account, bool service)
    {
        (_store, _account) = (store, account);
        Confirm.Visibility = service ? Visibility.Collapsed : Visibility.Visible;
        store.Changed += OnChanged;
        Refresh(store.Current);
    }

    private void OnChanged(HostConfig config) => Dispatcher.BeginInvoke(() => Refresh(config));

    private void Refresh(HostConfig c)
    {
        _loading = true;
        Unattended.IsChecked = c.UnattendedEnabled;
        PasswordArea.Visibility = c.UnattendedEnabled ? Visibility.Visible : Visibility.Collapsed;
        PasswordState.Text = c.UnattendedPassword is null ? "Aucun mot de passe permanent : seuls les appareils de confiance peuvent se connecter." : "Un mot de passe permanent est défini.";
        PasswordNote.Text = $"Au moins {MinPassword} caractères. Il n'est jamais enregistré en clair ni envoyé sur le réseau.";
        ClearPassword.Visibility = c.UnattendedPassword is null ? Visibility.Collapsed : Visibility.Visible;

        TotpButton.Content = c.TotpSecret is not null ? "désactiver" : _pendingSecret is null ? "activer" : "annuler";
        TotpState.Text = c.TotpSecret is null
            ? "Demande en plus un code à usage unique de votre téléphone pour tout accès non assisté."
            : "Activée. Un code de votre application d'authentification est exigé pour l'accès non assisté.";
        RememberArea.Visibility = c.TotpSecret is null ? Visibility.Collapsed : Visibility.Visible;
        Remember.SelectedItem = Remember.Items.OfType<ComboBoxItem>().LastOrDefault(i => int.Parse((string)i.Tag) <= c.MfaRememberHours);

        Enrollment.IsChecked = c.AllowEnrollment;
        Confirm.IsChecked = c.ConfirmAttended;
        Awake.IsChecked = c.KeepAwake;
        Ui.FillPermissions(Defaults, c.DefaultPermissions, p => _store!.Update(x => x with { DefaultPermissions = p }));
        FillDevices(c);
        _loading = false;
    }

    private readonly HashSet<string> _expanded = [];

    private void FillDevices(HostConfig c)
    {
        Devices.Children.Clear();
        if (c.Trusted.Length == 0)
        {
            Devices.Children.Add(new TextBlock { Text = "Aucun appareil. Connectez-vous depuis un autre ordinateur, puis choisissez « faire confiance » dans la barre d'outils.", Style = (Style)FindResource("Note") });
            return;
        }
        foreach (var d in c.Trusted.OrderBy(t => t.Name))
        {
            var rights = new StackPanel { Margin = new Thickness(0, 8, 0, 4), Visibility = _expanded.Contains(d.Id) ? Visibility.Visible : Visibility.Collapsed };
            Ui.FillPermissions(rights, d.Permissions, p => _store!.Update(x => x.Trusted.FirstOrDefault(t => t.Id == d.Id) is { } t ? x.WithTrusted(t with { Permissions = p }) : x));

            var edit = new Button { Content = "Droits", Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            edit.Click += (_, _) =>
            {
                if (!_expanded.Remove(d.Id)) _expanded.Add(d.Id);
                rights.Visibility = _expanded.Contains(d.Id) ? Visibility.Visible : Visibility.Collapsed;
            };
            var revoke = new Button { Content = "Révoquer", Style = (Style)FindResource("Danger"), VerticalAlignment = VerticalAlignment.Center };
            revoke.Click += (_, _) => _store!.Update(x => x.Without(d.Id));

            var row = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(edit);
            buttons.Children.Add(revoke);
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = d.Name, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = $"{DeviceId.Format(d.Id)} · ajouté {Ui.Ago(d.Added)} · vu {Ui.Ago(d.LastSeen)}", Style = (Style)FindResource("Note"), FontSize = 12.5 });
            row.Children.Add(text);

            var content = new StackPanel();
            content.Children.Add(row);
            content.Children.Add(rights);
            var line = new Border { Child = content, Padding = new Thickness(0, 10, 0, 10), BorderThickness = new Thickness(0, 1, 0, 0) };
            line.SetResourceReference(Border.BorderBrushProperty, "Line");
            Devices.Children.Add(line);
        }
    }

    // Checked/Unchecked plutôt que Click : fonctionne aussi avec les lecteurs d'écran.
    private void OnUnattended(object sender, RoutedEventArgs e) { if (!_loading) _store!.Update(c => c with { UnattendedEnabled = Unattended.IsChecked == true }); }

    private async void OnSavePassword(object sender, RoutedEventArgs e)
    {
        var password = Password1.Password;
        if (password.Length < MinPassword) { PasswordNote.Text = $"Ce mot de passe est trop court : {MinPassword} caractères au minimum."; return; }
        if (password != Password2.Password) { PasswordNote.Text = "Les deux saisies sont différentes."; return; }
        var button = (Button)sender;
        button.IsEnabled = false;
        var verifier = await Task.Run(() => PasswordVerifier.Create(password));
        button.IsEnabled = true;
        Password1.Clear();
        Password2.Clear();
        _store!.Update(c => c with { UnattendedPassword = verifier });
    }

    private void OnClearPassword(object sender, RoutedEventArgs e) => _store!.Update(c => c with { UnattendedPassword = null });

    private void OnTotp(object sender, RoutedEventArgs e)
    {
        if (_store!.Current.TotpSecret is not null)
        {
            if (DialogWindow.Confirm(Window.GetWindow(this)!, "Désactiver la double authentification", "L'accès non assisté ne sera plus protégé que par le mot de passe ou la clé de l'appareil.", "Désactiver"))
                _store.Update(c => c with { TotpSecret = null, LastTotpStep = 0 });
            return;
        }
        if (_pendingSecret is not null) { CloseTotpSetup(); return; } // le bouton indique alors « Annuler »
        _pendingSecret = Totp.NewSecret();
        TotpButton.Content = "annuler";
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(Totp.ProvisioningUri(_pendingSecret, _account), QRCodeGenerator.ECCLevel.M);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(new PngByteQRCode(data).GetGraphic(6, drawQuietZones: false));
        image.EndInit();
        Qr.Source = image;
        TotpKey.Text = string.Join(' ', Totp.ToBase32(_pendingSecret).Chunk(4).Select(x => new string(x)));
        TotpCode.Clear();
        TotpError.Text = "";
        TotpSetup.Visibility = Visibility.Visible;
        TotpCode.Focus();
    }

    private void OnTotpConfirm(object sender, RoutedEventArgs e)
    {
        // Le code est vérifié avant l'activation : impossible de s'enfermer dehors avec une clé mal enregistrée.
        if (_pendingSecret is not { } secret || Totp.Verify(secret, TotpCode.Text, DateTimeOffset.UtcNow, 0) is not { } step)
        {
            TotpError.Text = "Code incorrect. Vérifiez l'heure du téléphone et de l'ordinateur, puis saisissez le code suivant.";
            return;
        }
        CloseTotpSetup();
        _store!.Update(c => c with { TotpSecret = secret, LastTotpStep = step });
    }

    private void CloseTotpSetup()
    {
        _pendingSecret = null;
        Qr.Source = null;
        TotpKey.Clear();
        TotpSetup.Visibility = Visibility.Collapsed;
        TotpButton.Content = "activer";
    }

    private void OnRemember(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _store is null || Remember.SelectedItem is not ComboBoxItem item) return;
        // Un délai raccourci s'applique tout de suite : les mémorisations en cours sont oubliées.
        _store.Update(c => c with { MfaRememberHours = int.Parse((string)item.Tag), Trusted = [.. c.Trusted.Select(t => t with { MfaUntil = null })] });
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (!_loading) _store!.Update(c => c with { AllowEnrollment = Enrollment.IsChecked == true, ConfirmAttended = Confirm.IsChecked == true, KeepAwake = Awake.IsChecked == true });
    }

    public void Dispose() { if (_store is not null) _store.Changed -= OnChanged; }
}
