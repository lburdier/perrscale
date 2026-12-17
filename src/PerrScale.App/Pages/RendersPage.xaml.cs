using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace PerrScale.App.Pages;

public partial class RendersPage : UserControl, IDisposable
{
    private readonly RenderCenter _center;
    private readonly AppCore _core;

    public RendersPage(AppCore core)
    {
        _core = core;
        _center = core.Renders;
        InitializeComponent();
        List.Bind(_center);
        _center.Items.CollectionChanged += OnItems;
        OnItems(null, null);
    }

    private void OnItems(object? sender, NotifyCollectionChangedEventArgs? e) => Empty.Visibility = _center.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnRenderServer(object sender, RoutedEventArgs e) => new Windows.RenderServerWindow(_core) { Owner = Window.GetWindow(this) }.Show();

    public void Dispose() => _center.Items.CollectionChanged -= OnItems;
}
