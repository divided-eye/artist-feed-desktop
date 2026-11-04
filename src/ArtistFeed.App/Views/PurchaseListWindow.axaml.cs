using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using ArtistFeed.App.ViewModels;

namespace ArtistFeed.App.Views;

public partial class PurchaseListWindow : Window
{
    public PurchaseListWindow()
    {
        InitializeComponent();
        Services.Display.Attach(this);
        Activated += (_, _) => (DataContext as PurchaseListViewModel)?.Load();     // owned or saved meanwhile
    }

    async void CopyLinks(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PurchaseListViewModel vm || Clipboard == null) return;
        try
        {
            await Clipboard.SetTextAsync(vm.Links);
            if (sender is Button b) { b.Content = "Copied"; await Task.Delay(1500); b.Content = "Copy links"; }
        }
        catch (Exception) { }
    }

    void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
