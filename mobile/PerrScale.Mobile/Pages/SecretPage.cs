namespace PerrScale.Mobile.Pages;

/// <summary>Demande de code, de mot de passe ou de code de vérification, sans que la saisie s'affiche.</summary>
public sealed class SecretPage : ContentPage
{
    /// <summary>Saisie, ou "" pour demander l'accord de la personne présente ; null si annulé.</summary>
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Entry _field;

    private SecretPage(string title, string text, bool problem, bool secret, bool approval, bool numeric)
    {
        _field = Theme.Field(numeric ? "123456" : "code ou mot de passe", numeric ? Keyboard.Numeric : Keyboard.Default);
        _field.IsPassword = !numeric;
        _field.IsVisible = secret;
        _field.Completed += (_, _) => Submit();
        var ok = Theme.Primary("se connecter");
        ok.IsVisible = secret;
        ok.Clicked += (_, _) => Submit();
        var ask = Theme.Plain("demander l'accord sur place");
        ask.IsVisible = approval;
        ask.Clicked += async (_, _) => { _answer.TrySetResult(""); await Navigation.PopModalAsync(); };
        var cancel = Theme.Plain("annuler");
        cancel.Clicked += async (_, _) => { _answer.TrySetResult(null); await Navigation.PopModalAsync(); };
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new(24, 48, 24, 24),
                Spacing = 14,
                Children = { Theme.Title(title, 30), Theme.Text(text, 15, problem ? Theme.Bad : Theme.Muted), _field, ok, ask, cancel }
            }
        };
    }

    private async void Submit()
    {
        if (string.IsNullOrEmpty(_field.Text)) return;
        _answer.TrySetResult(_field.Text);
        await Navigation.PopModalAsync();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (_field.IsVisible) _field.Focus();
    }

    protected override bool OnBackButtonPressed() { _answer.TrySetResult(null); return base.OnBackButtonPressed(); }

    public static async Task<string?> AskAsync(INavigation navigation, string title, string text, bool problem, bool secret = true, bool approval = false, bool numeric = false)
    {
        var page = new SecretPage(title, text, problem, secret, approval, numeric);
        await MainThread.InvokeOnMainThreadAsync(() => navigation.PushModalAsync(page));
        return await page._answer.Task;
    }
}
