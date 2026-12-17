using PerrScale.Mobile.Pages;

namespace PerrScale.Mobile;

/// <summary>Palette et polices de lburdier.fr, comme le thème sombre de la version PC.</summary>
public static class Theme
{
    public static readonly Color Bg = Color.FromArgb("#0A0A0A");
    public static readonly Color Surface = Color.FromArgb("#141414");
    public static readonly Color SurfaceHover = Color.FromArgb("#1F1F1E");
    public static readonly Color Line = Color.FromArgb("#2B2B2A");
    public static readonly Color Edge = Color.FromArgb("#505050");
    public static readonly Color Ink = Color.FromArgb("#F4F4F2");
    public static readonly Color Muted = Color.FromArgb("#969695");
    public static readonly Color Faint = Color.FromArgb("#757574");
    public static readonly Color Good = Color.FromArgb("#4ADE80");
    public static readonly Color Warn = Color.FromArgb("#F5B84B");
    public static readonly Color Bad = Color.FromArgb("#FF5A4A");

    public static Label Title(string text, double size = 34) => new() { Text = text, FontFamily = "Display", FontSize = size, TextColor = Ink, CharacterSpacing = -1 };
    public static Label Text(string text = "", double size = 15, Color? color = null) => new() { Text = text, FontFamily = "Body", FontSize = size, TextColor = color ?? Ink, LineBreakMode = LineBreakMode.WordWrap };
    public static Label Note(string text = "") => Text(text, 13.5, Muted);
    public static Label Head(string text) => new() { Text = text, FontFamily = "Body", FontSize = 13, TextColor = Muted, Margin = new(0, 22, 0, 8) };
    public static BoxView Rule() => new() { HeightRequest = 1, Color = Line, Margin = new(0, 4) };

    /// <summary>Le bouton plein du site : fond clair, texte noir.</summary>
    public static Button Primary(string text) => new() { Text = text, FontFamily = "BodySemiBold", FontSize = 15, BackgroundColor = Ink, TextColor = Bg, CornerRadius = 3, HeightRequest = 48, Padding = new(18, 0) };
    public static Button Plain(string text) => new() { Text = text, FontFamily = "BodyMedium", FontSize = 15, BackgroundColor = Surface, TextColor = Ink, CornerRadius = 3, HeightRequest = 48, BorderColor = Line, BorderWidth = 1, Padding = new(18, 0) };

    public static Entry Field(string placeholder, Keyboard? keyboard = null) => new()
    {
        Placeholder = placeholder, PlaceholderColor = Faint, TextColor = Ink, BackgroundColor = Surface, FontFamily = "Body", FontSize = 16,
        HeightRequest = 50, Keyboard = keyboard ?? Keyboard.Default, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    };
}

public sealed class App : Application
{
    public App()
    {
        UserAppTheme = AppTheme.Dark;
        Resources.Add(new Style(typeof(NavigationPage))
        {
            Setters = { new() { Property = NavigationPage.BarBackgroundColorProperty, Value = Theme.Bg }, new() { Property = NavigationPage.BarTextColorProperty, Value = Theme.Ink } }
        });
        Resources.Add(new Style(typeof(ContentPage)) { ApplyToDerivedTypes = true, Setters = { new() { Property = VisualElement.BackgroundColorProperty, Value = Theme.Bg } } });
        MainPage = new NavigationPage(new StartPage());
        // Le clavier du téléphone pousse l'écran vers le haut au lieu de cacher les touches Échap, Tab, flèches…
        Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.Application.SetWindowSoftInputModeAdjust(this, Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific.WindowSoftInputModeAdjust.Resize);
    }
}

/// <summary>Le temps de lire l'identité dans le coffre d'Android, puis la liste ou le premier réglage.</summary>
public sealed class StartPage : ContentPage
{
    public StartPage()
    {
        NavigationPage.SetHasNavigationBar(this, false);
        Content = new ActivityIndicator { IsRunning = true, Color = Theme.Ink, VerticalOptions = LayoutOptions.Center, HorizontalOptions = LayoutOptions.Center };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            var core = MobileCore.Current ?? await MobileCore.LoadAsync();
            Page next = core.Configured ? new ComputersPage(core) : new SetupPage(core, first: true);
            Navigation.InsertPageBefore(next, this);
            await Navigation.PopAsync(false);
        }
        catch (Exception e)
        {
            Content = new VerticalStackLayout { Padding = 28, Spacing = 12, VerticalOptions = LayoutOptions.Center, Children = { Theme.Title("PerrScale", 28), Theme.Text($"Démarrage impossible : {e.Message}", 15, Theme.Bad) } };
        }
    }
}
