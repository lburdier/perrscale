using System.Windows;

namespace PerrScale.App.Windows;

/// <summary>Confirmation ou saisie courte. Le bouton d'action porte le nom de ce qu'il fait.</summary>
public partial class DialogWindow : Window
{
    private DialogWindow(Window owner, string title, string message, string action)
    {
        InitializeComponent();
        App.ThemeTitleBar(this);
        Owner = owner;
        Title = title;
        Message.Text = message;
        Ok.Content = char.ToLower(action[0]) + action[1..];
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    public static bool Confirm(Window owner, string title, string message, string action) =>
        new DialogWindow(owner, title, message, action).ShowDialog() == true;

    /// <summary>Saisie masquée, avec une case « mémoriser » décochée d'office.</summary>
    public static (string Secret, bool Keep)? AskSecret(Window owner, string title, string message, string action, string keep)
    {
        var w = new DialogWindow(owner, title, message, action);
        w.SecretForm.Visibility = Visibility.Visible;
        w.Keep.Content = new System.Windows.Controls.TextBlock { Text = keep };
        w.Loaded += (_, _) => w.Secret.Focus();
        return w.ShowDialog() == true && w.Secret.Password.Length > 0 ? (w.Secret.Password, w.Keep.IsChecked == true) : null;
    }

    public static string? Ask(Window owner, string title, string message, string action, string initial = "")
    {
        var w = new DialogWindow(owner, title, message, action);
        w.Input.Visibility = Visibility.Visible;
        w.Input.Text = initial;
        w.Loaded += (_, _) => { w.Input.Focus(); w.Input.SelectAll(); };
        return w.ShowDialog() == true && w.Input.Text.Trim() is { Length: > 0 } text ? text : null;
    }
}
