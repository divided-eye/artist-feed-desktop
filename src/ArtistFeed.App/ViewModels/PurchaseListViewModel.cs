using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ArtistFeed.App.Services;
using ArtistFeed.Core;

namespace ArtistFeed.App.ViewModels;

/// <summary>One saved link in the purchase list.</summary>
public partial class PurchaseRowViewModel : ObservableObject
{
    public PurchaseItem Item { get; }
    [ObservableProperty] private Bitmap? _cover;

    public PurchaseRowViewModel(PurchaseItem item, ImageCache images)
    {
        Item = item;
        _ = LoadCoverAsync(images);
    }

    async Task LoadCoverAsync(ImageCache images)
    {
        if (Item.Image.Length == 0) return;
        var bmp = await images.GetAsync(Item.Image);
        if (bmp != null) Avalonia.Threading.Dispatcher.UIThread.Post(() => Cover = bmp);
    }

    public string Name => string.Join(" — ", new[] { Item.Artist, Item.Title }.Where(x => x.Length > 0));
    public string Sub
    {
        get
        {
            var what = Item.Kind == "track" ? (Item.Release.Length > 0 ? $"from {Item.Release}" : "track") : "release";
            var when = DateTime.TryParse(Item.AddedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var t) ? t.ToLocalTime().ToString("d") : "";
            return string.Join(" · ", new[] { what, when.Length > 0 ? "saved " + when : "" }.Where(x => x.Length > 0));
        }
    }
    public bool IsOwned => Item.Owned == "yes";
    public string OwnedTag => Item.Owned == "yes" ? "Owned" : Item.Owned == "part" ? $"{Item.OwnedTracks} of {Item.AllTracks} tracks owned" : "";
    public bool HasTag => OwnedTag.Length > 0;
    public string OwnedTip => IsOwned ? "In your Bandcamp purchases" : "Some of its tracks are in your Bandcamp purchases";
}

/// <summary>The purchase list window: every link saved with Save in the feed, newest first, to go back and buy.</summary>
public partial class PurchaseListViewModel(MainViewModel main) : ObservableObject
{
    Engine Engine => main.Engine;
    public ObservableCollection<PurchaseRowViewModel> Items { get; } = new();
    [ObservableProperty] private string _total = "";
    [ObservableProperty] private string _friday = "";
    [ObservableProperty] private bool _fridaySoon;
    [ObservableProperty] private bool _fridayToday;
    [ObservableProperty] private bool _canRemoveOwned;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _hint = "";
    public bool HasFriday => Friday.Length > 0;
    partial void OnFridayChanged(string value) => OnPropertyChanged(nameof(HasFriday));

    /// <summary>The list's order, remembered (as the web version remembers it in the browser).</summary>
    public Option[] SortOptions { get; } =
    {
        new("new", "Newest saved first"), new("old", "Oldest saved first"), new("artist", "Artist (A to Z)"),
        new("title", "Title (A to Z)"), new("open", "Not owned first"),
    };
    Option? _sort;
    public Option Sort
    {
        get => _sort ??= SortOptions.FirstOrDefault(o => o.Value == Engine.Db.KvGet("purchase_sort")) ?? SortOptions[0];
        set
        {
            if (value == null || value == _sort) return;
            _sort = value;
            Engine.Db.KvSet("purchase_sort", value.Value);
            OnPropertyChanged();
            Load();
        }
    }

    static readonly StringComparer Words = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture,
        System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace);

    /// <summary>Items come newest saved first; ties keep that order.</summary>
    List<PurchaseItem> Sorted(List<PurchaseItem> items) => Sort.Value switch
    {
        "old" => Enumerable.Reverse(items).ToList(),
        "artist" => items.OrderBy(i => i.Artist, Words).ThenBy(i => i.Title, Words).ToList(),
        "title" => items.OrderBy(i => i.Title, Words).ThenBy(i => i.Artist, Words).ToList(),
        "open" => items.OrderBy(i => i.Owned == "yes").ToList(),
        _ => items,
    };

    public void Load()
    {
        var items = Engine.PurchaseList.Items();
        Items.Clear();
        foreach (var i in Sorted(items)) Items.Add(new PurchaseRowViewModel(i, main.Images));
        var open = items.Count(i => i.Owned != "yes");
        Total = items.Count == 0 ? "" : $"· {items.Count}" + (open != items.Count ? $", {open} not owned yet" : "");
        CanRemoveOwned = items.Any(i => i.Owned == "yes");
        IsEmpty = items.Count == 0;
        Friday = main.FridayText();
        FridayToday = main.FridayToday;
        FridaySoon = main.FridaySoon;
        Hint = Engine.LinkFinder.CollectionFan().Length > 0
            ? "The Bandcamp tracks and releases you saved with Save in the feed (the Save column in the list, or the button on a Bandcamp card). Click one to open its Bandcamp page. Once you buy one it says Owned."
            : "The Bandcamp tracks and releases you saved with Save in the feed. Click one to open its Bandcamp page. Set your Bandcamp username in Link Finder to see which ones you already own.";
    }

    /// <summary>Every link, one per line (for Copy links).</summary>
    public string Links => string.Join(Environment.NewLine, Items.Select(i => i.Item.Url));

    [RelayCommand]
    static void Open(PurchaseRowViewModel row) => Desktop.Open(row.Item.Url);

    [RelayCommand]
    void Remove(PurchaseRowViewModel row)
    {
        Engine.PurchaseList.Remove(row.Item.Url);
        main.MarkSaved(row.Item.Url, false);
        main.RefreshPurchaseList();
        Load();
    }

    [RelayCommand]
    void RemoveOwned()
    {
        Engine.PurchaseList.RemoveOwned();
        main.SyncSaved();
        Load();
    }
}
