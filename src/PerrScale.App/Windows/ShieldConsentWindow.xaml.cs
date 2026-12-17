using System.Windows;
using PerrScale.App.Pages;
using PerrScale.Core.Security;

namespace PerrScale.App.Windows;

/// <summary>Accord de l'ordinateur à verrouiller, avec le mot de passe qui lèvera l'écran sur place. Sans réponse, rien n'est accepté.</summary>
public partial class ShieldConsentWindow : Window
{
    private readonly AppCore _core;
    private readonly bool _needsPassword;

    /// <param name="by">Appareil distant qui demande à verrouiller ; null si la demande est faite sur place.</param>
    public ShieldConsentWindow(AppCore core, string? by, bool andLock = true)
    {
        _core = core;
        _needsPassword = core.HostConfig.Current.UnattendedPassword is null;
        InitializeComponent();
        App.ThemeTitleBar(this);
        Detail.Text = (by is null ? "" : $"« {by} », qui contrôle cet ordinateur, veut {(andLock ? "l'afficher maintenant" : "qu'il s'affiche dès que quelqu'un touche le clavier ou la souris")}. ")
            + "L'écran de verrouillage PerrScale couvre tous les écrans. Les programmes restent ouverts, mais personne ne peut s'en servir tant qu'il n'est pas levé, à distance ou sur place.";
        PasswordText.Text = _needsPassword
            ? "Choisissez le mot de passe qui lèvera cet écran sur place. Prenez-en un différent de celui de Windows."
            : "Sur place, il se lève avec le mot de passe permanent déjà défini pour l'accès à distance à cet ordinateur.";
        PasswordForm.Visibility = _needsPassword ? Visibility.Visible : Visibility.Collapsed;
        AcceptButton.Content = by is null || !andLock ? "accepter" : "accepter et verrouiller";
    }

    public bool Accepted { get; private set; }

    private async void OnAccept(object sender, RoutedEventArgs e)
    {
        PasswordVerifier? verifier = null;
        if (_needsPassword)
        {
            var password = Password1.Password;
            if (password.Length < SecurityPanel.MinPassword) { Say($"Ce mot de passe est trop court : {SecurityPanel.MinPassword} caractères au minimum."); return; }
            if (password != Password2.Password) { Say("Les deux saisies sont différentes."); return; }
            AcceptButton.IsEnabled = false;
            verifier = await Task.Run(() => PasswordVerifier.Create(password));
            if (!IsLoaded) return; // refermée pendant le calcul
        }
        _core.HostConfig.Update(c => c with { ShieldAccepted = true, ShieldPassword = verifier ?? c.ShieldPassword });
        Accepted = true;
        Close();
    }

    private void Say(string problem) { Problem.Text = problem; Problem.Visibility = Visibility.Visible; }
    private void OnRefuse(object sender, RoutedEventArgs e) => Close();
}
