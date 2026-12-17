using PerrScale.Core.Identity;
using PerrScale.Core.Signaling;

namespace PerrScale.Mobile.Pages;

/// <summary>Serveur PerrScale, clé d'accès et nom du téléphone : les mêmes que dans les réglages de la version PC.</summary>
public sealed class SetupPage : ContentPage
{
    private readonly MobileCore _core;
    private readonly bool _first;
    private readonly Entry _server, _key, _name;
    private readonly Label _problem;

    public SetupPage(MobileCore core, bool first)
    {
        (_core, _first) = (core, first);
        Title = first ? "" : "Réglages";
        NavigationPage.SetHasNavigationBar(this, !first);
        _server = Theme.Field("exemple.fr ou wss://exemple.fr:8443", Keyboard.Url);
        _server.Text = core.Settings.ServerUrl;
        _key = Theme.Field("clé d'accès du serveur (si elle existe)");
        _key.IsPassword = true;
        _key.Text = core.AccessKey;
        _name = Theme.Field("nom affiché sur les PC");
        _name.Text = core.Settings.DeviceName;
        _problem = Theme.Text("", 14, Theme.Bad);
        var save = Theme.Primary(first ? "commencer" : "enregistrer");
        save.Clicked += OnSave;

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new(24, first ? 48 : 16, 24, 32),
                Children =
                {
                    Theme.Title(first ? "PerrScale" : "Réglages", first ? 44 : 34),
                    Theme.Note(first
                        ? "Contrôlez vos ordinateurs depuis ce téléphone. Indiquez le serveur que vous utilisez dans PerrScale sur PC : réglages › serveur."
                        : "Les mêmes que dans les réglages de PerrScale sur PC."),
                    Theme.Head("serveur"), _server,
                    Theme.Head("clé d'accès"), _key,
                    Theme.Head("nom de ce téléphone"), _name,
                    Theme.Head("identifiant de ce téléphone"),
                    Theme.Text(DeviceId.Format(core.Identity.Id), 18),
                    Theme.Note("Les PC l'affichent dans leur journal et dans la liste de leurs appareils de confiance."),
                    new BoxView { HeightRequest = 24, Color = Colors.Transparent },
                    _problem,
                    save
                }
            }
        };
    }

    private async void OnSave(object? sender, EventArgs e)
    {
        _problem.Text = "";
        if (ServerEndpoint.Normalize(_server.Text) is null) { _problem.Text = "Adresse de serveur invalide."; return; }
        await _core.ConfigureAsync(_server.Text!, _key.Text, _name.Text ?? "");
        if (_first)
        {
            Navigation.InsertPageBefore(new ComputersPage(_core), this);
            await Navigation.PopAsync(false);
        }
        else await Navigation.PopAsync();
    }
}
