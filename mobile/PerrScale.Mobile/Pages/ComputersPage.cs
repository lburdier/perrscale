using PerrScale.Core.Identity;
using PerrScale.Core.Signaling;

namespace PerrScale.Mobile.Pages;

/// <summary>Vos ordinateurs et leur état en direct. Un appui ouvre l'écran, un appui long propose le reste.</summary>
public sealed class ComputersPage : ContentPage
{
    private readonly MobileCore _core;
    private readonly VerticalStackLayout _list = new();
    private readonly Label _server = Theme.Note();

    public ComputersPage(MobileCore core)
    {
        _core = core;
        Title = "";
        ToolbarItems.Add(new ToolbarItem("ajouter", null, OnAdd));
        ToolbarItems.Add(new ToolbarItem("réglages", null, async () => await Navigation.PushAsync(new SetupPage(_core, first: false))));
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new(24, 8, 24, 32),
                Children = { Theme.Title("Ordinateurs"), _server, new BoxView { HeightRequest = 18, Color = Colors.Transparent }, _list }
            }
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _core.Changed += Refresh;
        Refresh();
    }

    protected override void OnDisappearing()
    {
        _core.Changed -= Refresh;
        base.OnDisappearing();
    }

    private static (string Text, Color Color) Presence(PresenceState? state) => state switch
    {
        PresenceState.Online => ("en ligne", Theme.Good),
        PresenceState.Locked => ("verrouillé", Theme.Warn),
        PresenceState.Sleeping => ("en veille", Theme.Muted),
        _ => ("hors ligne", Theme.Faint)
    };

    private void Refresh()
    {
        // Une clé refusée ou un serveur injoignable se dit tout de suite, au lieu d'une attente sans fin.
        _server.Text = _core.ServerConnected ? $"Connecté au serveur · ce téléphone : {DeviceId.Format(_core.Identity.Id)}"
            : _core.Signaling?.LastError is { } error ? $"{error} Nouvelle tentative… (réglages pour corriger)" : "Connexion au serveur…";
        _server.TextColor = _core.ServerConnected || _core.Signaling?.LastError is null ? Theme.Muted : Theme.Bad;
        _list.Children.Clear();
        var computers = _core.Settings.Computers
            .OrderBy(c => _core.PresenceOf(c.Id) is PresenceState.Online or PresenceState.Locked ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (computers.Count == 0)
        {
            _list.Children.Add(Theme.Rule());
            _list.Children.Add(Theme.Text("Aucun ordinateur pour l'instant.", 16));
            _list.Children.Add(Theme.Note("Touchez « ajouter », puis saisissez l'identifiant à 12 chiffres affiché sur l'accueil de PerrScale, et son code de connexion."));
            return;
        }
        foreach (var computer in computers)
        {
            var (text, color) = Presence(_core.PresenceOf(computer.Id));
            var guard = _core.GuardOf(computer.Id);
            if (guard != PresenceGuard.None) text += guard.HasFlag(PresenceGuard.Shielded) ? " · verrou PerrScale" : " · sous garde";
            var row = new Grid
            {
                ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) },
                Padding = new(0, 16),
                ColumnSpacing = 14,
                BackgroundColor = Colors.Transparent
            };
            row.Add(new Microsoft.Maui.Controls.Shapes.Ellipse { Fill = color, WidthRequest = 9, HeightRequest = 9, VerticalOptions = LayoutOptions.Center });
            row.Add(new VerticalStackLayout
            {
                Spacing = 2,
                Children = { new Label { Text = computer.Name, FontFamily = "BodySemiBold", FontSize = 17, TextColor = Theme.Ink, LineBreakMode = LineBreakMode.TailTruncation }, Theme.Note($"{DeviceId.Format(computer.Id)} · {text}") }
            }, 1);
            row.Add(new Label { Text = "→", FontSize = 20, TextColor = Theme.Ink, VerticalOptions = LayoutOptions.Center }, 2);
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await Navigation.PushAsync(new ViewerPage(_core, computer.Id, computer.Name));
            row.GestureRecognizers.Add(tap);
            var more = new SwipeItem { Text = "plus", BackgroundColor = Theme.SurfaceHover };
            more.Invoked += async (_, _) => await MoreAsync(computer);
            var swipe = new SwipeView { RightItems = new SwipeItems { more }, Content = row, BackgroundColor = Theme.Bg };
            _list.Children.Add(Theme.Rule());
            _list.Children.Add(swipe);
        }
        _list.Children.Add(Theme.Rule());
        _list.Children.Add(Theme.Note("Glissez une ligne vers la gauche pour renommer, réveiller ou oublier un ordinateur."));
    }

    private async Task MoreAsync(MobileComputer computer)
    {
        var choice = await DisplayActionSheet(computer.Name, "annuler", "oublier", "renommer", "réveiller");
        switch (choice)
        {
            case "renommer":
                var name = await DisplayPromptAsync("Renommer", "Nom affiché sur ce téléphone", "enregistrer", "annuler", initialValue: computer.Name, maxLength: 60);
                if (!string.IsNullOrWhiteSpace(name)) _core.Remember(computer with { Name = name.Trim() });
                break;
            case "réveiller":
                if (computer.MacAddresses.Length == 0) { await DisplayAlert("Réveil", "Connectez-vous une première fois à cet ordinateur : il donnera alors de quoi le réveiller.", "ok"); break; }
                var relays = await _core.WakeAsync(computer);
                await DisplayAlert("Réveil", relays > 0 ? $"Demande envoyée, aussi par {relays} {(relays == 1 ? "autre ordinateur allumé" : "autres ordinateurs allumés")}. Il apparaîtra en ligne d'ici une minute s'il accepte le réveil par le réseau."
                    : "Demande envoyée. Sans autre PC allumé sur son réseau, elle ne l'atteint que si ce téléphone est sur le même Wi-Fi.", "ok");
                break;
            case "oublier":
                if (await DisplayAlert("Oublier", $"Retirer {computer.Name} de ce téléphone ? Il faudra son code pour s'y reconnecter.", "oublier", "annuler")) _core.Forget(computer.Id);
                break;
        }
    }

    private async void OnAdd()
    {
        var input = await DisplayPromptAsync("Ajouter un ordinateur", "Identifiant à 12 chiffres, affiché sur l'accueil de PerrScale.", "continuer", "annuler", "123 456 789 012", 20, Keyboard.Numeric);
        if (input is null) return;
        if (DeviceId.Parse(input) is not { } id) { await DisplayAlert("Identifiant invalide", "Il compte 12 chiffres, comme « 123 456 789 012 ».", "ok"); return; }
        await Navigation.PushAsync(new ViewerPage(_core, id, _core.Saved(id)?.Name ?? DeviceId.Format(id)));
    }
}
