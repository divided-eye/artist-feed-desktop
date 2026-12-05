using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ArtistFeed.App.Services;
using ArtistFeed.Core;

namespace ArtistFeed.App.ViewModels;

/// <summary>What the window can do for a view model: ask, pick files, open other windows.</summary>
public interface IUi
{
    Task<bool> ConfirmAsync(string title, string message, string yes = "OK", string no = "Cancel", bool danger = false);
    Task ShowPurchaseListAsync();
    Task<string?> SaveFileAsync(string title, string suggestedName, string text);
    Task<string?> OpenTextFileAsync(string title);
    Task<string?> OpenDatabaseFileAsync();
    Task<byte[]?> OpenTableFileAsync(string title);
    Task ShowTrackedArtistsAsync();
    Task ShowLinkFinderAsync();
    Task ShowSettingsAsync();
    void ShowPlayer(PlayItem item, PlayerPage page);
    void HidePlayer();
}

public partial class MainViewModel : ObservableObject
{
    public const int Page = 60, ListPage = 200;

    public Engine Engine { get; }
    public string DataFolder { get; }
    public ImageCache Images { get; }
    public IUi? Ui { get; set; }
    public string Version => "v" + Engine.Version + " desktop";

    public ObservableCollection<SiteChip> Chips { get; } = new();
    public ObservableCollection<ArtistOption> Artists { get; } = new();
    public ObservableCollection<Option> Years { get; } = new();
    public ObservableCollection<Option> Labels { get; } = new();
    public ObservableCollection<PostCardViewModel> Posts { get; } = new();
    public ObservableCollection<TrackRowViewModel> Rows { get; } = new();

    public List<Option> Kinds { get; } = new() { new("", "Any type"), new("album", "Albums & EPs"), new("track", "Single tracks") };
    public List<Option> LengthOptions { get; } = new()
    {
        new("", "Any length"), new("short", "Under 3 min"), new("medium", "3–6 min"), new("long", "6–10 min"), new("extended", "Over 10 min"),
    };
    public List<Option> Ranges { get; } = new()
    {
        new("", "Any date"), new("7", "Last 7 days"), new("30", "Last 30 days"), new("90", "Last 90 days"),
        new("365", "Last 12 months"), new("custom", "Date range…"),
    };
    public List<Option> DateBys { get; } = new() { new("posted", "by posted date"), new("released", "by release date") };
    public List<Option> MaxOptions { get; } = new()
    {
        new("", "All results"), new("25", "First 25"), new("50", "First 50"), new("100", "First 100"), new("250", "First 250"), new("500", "First 500"),
    };

    [ObservableProperty] private ArtistOption? _artist;
    [ObservableProperty] private string _search = "";
    /// <summary>The workspace menu: Every artist, then each workspace with how many artists it holds.</summary>
    public ObservableCollection<Option> WorkspaceOptions { get; } = new();
    [ObservableProperty] private Option? _workspace;
    [ObservableProperty] private bool _isGrid = true;
    [ObservableProperty] private Option? _year;
    [ObservableProperty] private Option? _label;
    [ObservableProperty] private Option? _kind;
    [ObservableProperty] private Option? _length;
    [ObservableProperty] private Option? _range;
    [ObservableProperty] private Option? _dateBy;
    [ObservableProperty] private DateTime? _since;
    [ObservableProperty] private DateTime? _until;
    [ObservableProperty] private bool _previewOnly;
    [ObservableProperty] private bool _noSamplePacks;
    [ObservableProperty] private bool _showHidden;
    [ObservableProperty] private int _hiddenCount;
    [ObservableProperty] private Option? _max;
    [ObservableProperty] private bool _canLoadMore;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _statusTip = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyTitle = "";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _sortKey = "posted";
    [ObservableProperty] private bool _sortAscending;
    [ObservableProperty] private bool _refreshDisabled;
    [ObservableProperty] private PlayItem? _playing;
    [ObservableProperty] private bool _hasFilters;

    int _offset;
    int _seq;
    bool _quiet;                    // while filters are being reset together
    bool _wasRefreshing;
    readonly DispatcherTimer _statusTimer;
    readonly DispatcherTimer _searchTimer;

    public bool IsList => !IsGrid;
    public bool ShowRangeBox => Range?.Value == "custom";
    public bool ShowDateBy => !string.IsNullOrEmpty(Range?.Value);

    public MainViewModel(Engine engine, string dataFolder)
    {
        Engine = engine;
        DataFolder = dataFolder;
        Images = new ImageCache(engine.MakeClient(), Path.Combine(dataFolder, "covers"));
        _quiet = true;
        _kind = Kinds[0];
        _length = LengthOptions[0];
        _range = Ranges[0];
        _dateBy = DateBys[0];
        _max = MaxOptions[0];
        LoadPrefs();
        _quiet = false;
        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); Reload(); };
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _statusTimer.Tick += (_, _) => UpdateStatus();
        _statusTimer.Start();
        engine.Refresher.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            try { UpdateStatus(); }
            catch (InvalidOperationException) { }            // the database has closed: the app is shutting down
        });
        RebuildChips();
        LoadArtists();
        LoadFacets();
        Reload();
        UpdateStatus();
    }

    // ---------- preferences kept between runs ----------

    void LoadPrefs()
    {
        var saved = Html.ParseJson(Engine.Db.KvGet("desktop_prefs")) as JsonObject;
        LoadColumns(saved);
        if (saved is not JsonObject p) return;
        _isGrid = p["view"]?.GetValue<string>() != "list";
        _previewOnly = p["hideNoPreview"]?.GetValue<bool>() ?? false;
        _noSamplePacks = p["hideSamples"]?.GetValue<bool>() ?? false;
        var max = p["maxResults"]?.GetValue<string>() ?? "";
        _max = MaxOptions.FirstOrDefault(o => o.Value == max) ?? MaxOptions[0];
        _sortKey = p["sort"]?.GetValue<string>() ?? "posted";
        _sortAscending = p["sortAsc"]?.GetValue<bool>() ?? false;
    }

    void SavePrefs()
    {
        var p = new JsonObject
        {
            ["view"] = IsGrid ? "grid" : "list", ["hideNoPreview"] = PreviewOnly, ["hideSamples"] = NoSamplePacks, ["maxResults"] = Max?.Value ?? "",
            ["sort"] = SortKey, ["sortAsc"] = SortAscending,
            ["list_order"] = new JsonArray(Columns.Select(c => (JsonNode?)c.Key).ToArray()),
            ["list_hidden"] = new JsonArray(Columns.Where(c => !c.Shown).Select(c => (JsonNode?)c.Key).ToArray()),
        };
        Engine.Db.KvSet("desktop_prefs", p.ToJsonString());
    }

    // ---------- filters ----------

    public void RebuildChips()
    {
        var selected = Chips.FirstOrDefault(c => c.IsChecked)?.Key;
        Chips.Clear();
        var on = Engine.Sites.Enabled();
        if (selected != null && !on.Contains(selected)) selected = null;
        Chips.Add(new SiteChip(null, "All", "#888888") { IsChecked = selected == null });
        foreach (var s in Engine.Sites.All.Where(s => on.Contains(s.Key)))
            Chips.Add(new SiteChip(s.Key, s.Label, s.Color) { IsChecked = selected == s.Key });
    }

    [RelayCommand]
    void PickSite(SiteChip chip)
    {
        foreach (var c in Chips) c.IsChecked = c == chip;
        Reload();
    }

    string? SelectedSource => Chips.FirstOrDefault(c => c.IsChecked)?.Key;

    public void LoadArtists()
    {
        var keep = Artist?.Id;
        _quiet = true;
        Artists.Clear();
        Artists.Add(new ArtistOption(null, "All artists"));
        foreach (var a in Engine.Db.ListArtists()) Artists.Add(new ArtistOption(a.Id, a.Name));
        Artist = Artists.FirstOrDefault(a => a.Id == keep) ?? Artists[0];
        var space = Workspace?.Value;
        WorkspaceOptions.Clear();
        WorkspaceOptions.Add(new Option("", "Every artist"));
        foreach (var (w, n) in Engine.Sites.WorkspaceCounts()) WorkspaceOptions.Add(new Option(w.Id, $"{w.Name} ({n})"));
        Workspace = WorkspaceOptions.FirstOrDefault(o => o.Value == space) ?? WorkspaceOptions[0];
        _quiet = false;
    }

    public void LoadFacets()
    {
        var f = Engine.Db.GetFacets();
        HiddenCount = f.Hidden;
        _quiet = true;
        var year = Year?.Value;
        var label = Label?.Value;
        Years.Clear();
        Years.Add(new Option("", "Any year"));
        foreach (var y in f.Years) Years.Add(new Option(y, y));
        Labels.Clear();
        Labels.Add(new Option("", "Any label"));
        Labels.Add(new Option("-", "No label"));
        foreach (var l in f.Labels) Labels.Add(new Option(l, l));
        Year = Years.FirstOrDefault(o => o.Value == year) ?? Years[0];      // a filter whose value no longer exists is dropped
        Label = Labels.FirstOrDefault(o => o.Value == label) ?? Labels[0];
        _quiet = false;
    }

    (string? Since, string? Until) DateRange()
    {
        var r = Range?.Value ?? "";
        if (r.Length == 0) return (null, null);
        string? Day(DateTime? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (r == "custom") return (Day(Since), Day(Until));
        return (DateTime.Now.Date.AddDays(-int.Parse(r, CultureInfo.InvariantCulture)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null);
    }

    public FeedFilter CurrentFilter()
    {
        var (since, until) = DateRange();
        var f = new FeedFilter
        {
            Source = SelectedSource,
            ArtistId = Artist?.Id,
            Query = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim(),
            Year = NullIfEmpty(Year?.Value),
            Label = NullIfEmpty(Label?.Value),
            Kind = NullIfEmpty(Kind?.Value),
            Length = NullIfEmpty(Length?.Value),
            ShowHidden = ShowHidden,
            PreviewOnly = PreviewOnly,
            NoSamplePacks = NoSamplePacks,
            Since = since,
            Until = until,
            DateByReleased = (since != null || until != null) && DateBy?.Value == "released",
        };
        return Engine.WithWorkspace(f, NullIfEmpty(Workspace?.Value));
    }

    static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    int MaxResults => int.TryParse(Max?.Value, out var n) ? n : 0;

    int PageSize(int size) => MaxResults > 0 ? Math.Max(0, Math.Min(size, MaxResults - _offset)) : size;

    partial void OnArtistChanged(ArtistOption? value) => FilterChanged();
    partial void OnSearchChanged(string value)
    {
        if (_quiet) return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }
    partial void OnWorkspaceChanged(Option? value) => FilterChanged();
    partial void OnYearChanged(Option? value) => FilterChanged();
    partial void OnLabelChanged(Option? value) => FilterChanged();
    partial void OnKindChanged(Option? value) => FilterChanged();
    partial void OnLengthChanged(Option? value) => FilterChanged();
    partial void OnRangeChanged(Option? value)
    {
        OnPropertyChanged(nameof(ShowRangeBox));
        OnPropertyChanged(nameof(ShowDateBy));
        if (value?.Value != "custom" || Since != null || Until != null) FilterChanged();
    }
    partial void OnDateByChanged(Option? value) => FilterChanged();
    partial void OnSinceChanged(DateTime? value) => FilterChanged();
    partial void OnUntilChanged(DateTime? value) => FilterChanged();
    partial void OnPreviewOnlyChanged(bool value) { SavePrefs(); FilterChanged(); }
    partial void OnNoSamplePacksChanged(bool value) { SavePrefs(); FilterChanged(); }
    partial void OnShowHiddenChanged(bool value) => FilterChanged();
    partial void OnMaxChanged(Option? value) { SavePrefs(); FilterChanged(); }
    partial void OnIsGridChanged(bool value)
    {
        OnPropertyChanged(nameof(IsList));
        SavePrefs();
        FilterChanged();
    }

    void FilterChanged()
    {
        if (_quiet) return;
        Reload();
    }

    [RelayCommand]
    void ClearFilters()
    {
        _quiet = true;
        foreach (var c in Chips) c.IsChecked = c.Key == null;
        Artist = Artists.FirstOrDefault();
        Search = "";
        Workspace = WorkspaceOptions.FirstOrDefault();
        Year = Years.FirstOrDefault();
        Label = Labels.FirstOrDefault();
        Kind = Kinds[0];
        Length = LengthOptions[0];
        Range = Ranges[0];
        Since = Until = null;
        ShowHidden = false;
        _quiet = false;
        Reload();
    }

    [RelayCommand] void ShowGrid() => IsGrid = true;
    [RelayCommand] void ShowList() => IsGrid = false;

    public void SortBy(string key)
    {
        if (SortKey == key) SortAscending = !SortAscending;
        else
        {
            SortKey = key;
            SortAscending = key is "artist" or "label" or "release" or "track";      // words A to Z, dates newest first
        }
        SavePrefs();
        Reload();
    }

    // ---------- loading ----------

    public void Reload()
    {
        _offset = 0;
        var seq = ++_seq;
        var f = CurrentFilter();
        HasFilters = SelectedSource != null || f.ArtistId != null || f.Query != null || f.Year != null || f.Label != null ||
                     f.Kind != null || f.Length != null || ShowHidden || !string.IsNullOrEmpty(Range?.Value) || !string.IsNullOrEmpty(Workspace?.Value);
        Error = "";
        try
        {
            if (IsGrid) LoadGrid(f, true, seq);
            else LoadList(f, true, seq);
        }
        catch (Exception e)
        {
            Error = e.Message;
        }
    }

    [RelayCommand]
    void LoadMore()
    {
        var f = CurrentFilter();
        try
        {
            if (IsGrid) LoadGrid(f, false, _seq);
            else LoadList(f, false, _seq);
        }
        catch (Exception e)
        {
            Error = e.Message;
        }
    }

    void LoadGrid(FeedFilter f, bool reset, int seq)
    {
        var want = PageSize(Page);
        var posts = want > 0 ? Engine.Db.Feed(f, Engine.Sites.Enabled(), want, _offset) : new List<FeedPost>();
        if (seq != _seq) return;
        Engine.PurchaseList.Annotate(posts);                  // Saved and Owned on Bandcamp cards
        if (reset) Posts.Clear();
        foreach (var p in posts) Posts.Add(new PostCardViewModel(p, Engine.Sites.Get(p.Source), Images, Playing?.Key));
        _offset += posts.Count;
        CanLoadMore = posts.Count == Page && !(MaxResults > 0 && _offset >= MaxResults);
        if (reset) Rows.Clear();
        ShowEmpty(Posts.Count == 0);
    }

    void LoadList(FeedFilter f, bool reset, int seq)
    {
        var want = PageSize(ListPage);
        var rows = want > 0 ? Engine.Db.Tracks(f, Engine.Sites.Enabled(), SortKey, SortAscending, want, _offset) : new List<TrackRow>();
        if (seq != _seq) return;
        Engine.PurchaseList.Annotate(rows);                   // Saved and Owned on Bandcamp rows
        if (reset) Rows.Clear();
        foreach (var r in rows) Rows.Add(new TrackRowViewModel(r, Engine.Sites.Get(r.Source), Playing?.Key));
        _offset += rows.Count;
        CanLoadMore = rows.Count == ListPage && !(MaxResults > 0 && _offset >= MaxResults);
        if (reset) Posts.Clear();
        ShowEmpty(Rows.Count == 0);
    }

    void ShowEmpty(bool none)
    {
        IsEmpty = none;
        if (!none) return;
        var artists = Artists.Count > 1;
        var space = Engine.Sites.WorkspaceCounts().FirstOrDefault(w => w.Space.Id == Workspace?.Value);
        if (space.Space != null && artists && space.Count == 0)
        {
            EmptyTitle = $"No artists in {space.Space.Name} yet";
            EmptyText = $"Tick the {space.Space.Name} box beside an artist in Tracked Artists, then Save.";
            return;
        }
        EmptyTitle = !artists ? "No artists yet" : HasFilters ? "Nothing matches" : "Nothing here yet";
        EmptyText = !artists ? "Use the Tracked Artists button to add your first one."
            : HasFilters ? "Try a different search or filter." : "New posts appear after the next refresh.";
    }

    // ---------- status and refresh ----------

    static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    static string Summary(Refresher.Summary? r) =>
        r == null ? "" : " · " + (r.New > 0 ? Plural(r.New, "new post") : "nothing new");

    // "Bandcamp 40 of 110, SoundCloud 80 of 190": pages per site, in the site buttons' order.
    string SitesText(IEnumerable<(string Key, int Pages, int Done)> sites, bool done)
    {
        var list = sites.ToList();
        if (list.Count < 2) return "";
        var order = Engine.Sites.All.Select(x => x.Key).ToList();
        return string.Join(", ", list.OrderBy(x => order.IndexOf(x.Key) is var i && i >= 0 ? i : 99)
            .Select(x => $"{Engine.Sites.Label(x.Key)} {(done ? $"{x.Done:N0} of " : "")}{x.Pages:N0}"));
    }

    public ObservableCollection<string> StatusDetails { get; } = new();
    [ObservableProperty] private bool _hasStatusDetails;
    [ObservableProperty] private bool _statusWarn;
    [ObservableProperty] private bool _canCheckQuiet;

    /// <summary>The details behind the ⓘ beside the status line: one line each.</summary>
    void ShowStatusDetails(Refresher r, bool refreshing, Refresher.Progress? progress, bool onHold)
    {
        var lines = new List<string>();
        var last = r.LastResult;
        if (refreshing)
        {
            var per = SitesText((progress?.By ?? new Dictionary<string, (int Pages, int Done)>()).Select(kv => (kv.Key, kv.Value.Pages, kv.Value.Done)), true);
            if (per.Length > 0) lines.Add("Pages checked so far: " + per);
            if (r.Queued) lines.Add("A full refresh follows when this one ends.");
        }
        else if (last != null)
        {
            var per = SitesText((last.Sites ?? new Dictionary<string, int>()).Select(kv => (kv.Key, kv.Value, 0)), false);
            if (per.Length > 0) lines.Add("Pages checked: " + per);
            if (last.Errors > 0) lines.Add($"{Plural(last.Errors, "page")} couldn't be read (see Tracked Artists).");
            if (last.Held > 0) lines.Add($"{Plural(last.Held, "Bandcamp page")} skipped{(last.LookupRunning ? " while a lookup ran" : "")}; tried again next time.");
            if (last.Resting > 0) lines.Add($"{Plural(last.Resting, "quiet Bandcamp page")} (no release in the last few months) left for a later check.");
        }
        if (onHold) lines.Add("Bandcamp checks are on hold while a lookup runs or Bandcamp has asked for a pause; they resume on the next refresh.");
        if (!lines.SequenceEqual(StatusDetails))
        {
            StatusDetails.Clear();
            foreach (var l in lines) StatusDetails.Add(l);
        }
        CanCheckQuiet = !refreshing && last?.Resting > 0;
        HasStatusDetails = lines.Count > 0 || CanCheckQuiet;
        StatusWarn = !refreshing && last?.Errors > 0;
    }

    [RelayCommand]
    void CheckQuiet()
    {
        var state = Engine.Refresher.RequestRefresh(everything: true);
        _wasRefreshing = true;
        CanCheckQuiet = false;
        Status = state == "queued" ? "Checking for new posts… (a full refresh follows)" : "Checking for new posts…";
    }

    static string ProgressText(Refresher.Progress? p)
    {
        if (p == null || p.Pages == 0) return "";
        var text = $" {p.Done:N0} of {p.Pages:N0} page{(p.Pages == 1 ? "" : "s")}";
        if (p.SecondsLeft is { } left && p.Done < p.Pages)
        {
            var min = (int)Math.Round(left / 60.0);
            text += " · " + (left < 60 ? "less than a minute left"
                : min < 60 ? $"about {min} min left"
                : $"about {min / 60} h {(min % 60 > 0 ? $"{min % 60} min " : "")}left");
        }
        return text;
    }

    public void UpdateStatus()
    {
        var r = Engine.Refresher;
        var refreshing = r.Refreshing;
        var progress = refreshing ? r.CurrentProgress() : null;
        // Posts found while a refresh runs can be shown straight away, without waiting for it to end.
        _newSoFar = progress?.New ?? 0;
        if (_newSoFar < _newShown) _newShown = 0;                // a new refresh has started
        NewWaiting = refreshing ? Math.Max(0, _newSoFar - _newShown) : 0;
        var onHold = Engine.Pace.OnHold || r.Held > 0;
        Status = refreshing
            ? "Checking for new posts…" + ProgressText(progress)
            : r.LastRefresh != null ? "Updated " + Show.Ago(r.LastRefresh) + Summary(r.LastResult) : "";
        ShowStatusDetails(r, refreshing, progress, onHold);
        RefreshDisabled = refreshing && r.Queued;
        RefreshPurchaseList();
        _statusTimer.Interval = TimeSpan.FromSeconds(refreshing ? 2 : 15);
        if (_wasRefreshing && !refreshing)
        {
            _newShown = 0;
            LoadArtists();
            LoadFacets();
            Reload();
        }
        _wasRefreshing = refreshing;
    }

    int _newSoFar, _newShown;
    [ObservableProperty] private int _newWaiting;
    public bool HasNewWaiting => NewWaiting > 0;
    public string NewWaitingLabel => $"Show {NewWaiting:N0} new post{(NewWaiting == 1 ? "" : "s")}";
    partial void OnNewWaitingChanged(int value)
    {
        OnPropertyChanged(nameof(HasNewWaiting));
        OnPropertyChanged(nameof(NewWaitingLabel));
    }

    /// <summary>Add the posts a running refresh has found so far; the refresh carries on.</summary>
    [RelayCommand]
    void ShowNew()
    {
        _newShown = _newSoFar;
        NewWaiting = 0;
        LoadArtists();
        LoadFacets();
        Reload();
    }

    [RelayCommand]
    void Refresh()
    {
        var state = Engine.Refresher.RequestRefresh();
        _wasRefreshing = true;
        Status = state == "queued" ? "Checking for new posts… (a full refresh follows)" : "Checking for new posts…";
    }

    [RelayCommand]
    async Task Export()
    {
        if (Ui == null) return;
        var f = CurrentFilter();
        var rows = Engine.Db.Tracks(f, Engine.Sites.Enabled(), SortKey, SortAscending, MaxResults > 0 ? MaxResults : null);
        await Ui.SaveFileAsync("Export the feed", "tracks.csv", "﻿" + FeedExport.TracksCsv(rows, Engine.Sites));
    }

    // ---------- playing, hiding, opening ----------

    [RelayCommand]
    void PlayCard(PostCardViewModel card)
    {
        if (!card.CanPlay)
        {
            Desktop.Open(card.Post.Url);
            return;
        }
        Play(card.Item);
        card.IsPlayed = true;
    }

    [RelayCommand]
    void PlayRow(TrackRowViewModel row)
    {
        if (!row.CanPlay)
        {
            Desktop.Open(row.Row.Url);
            return;
        }
        Play(row.Item);
        row.IsPlayed = true;
    }

    void Play(PlayItem item)
    {
        var page = Players.For(item);
        if (page == null) return;
        Playing = item;
        foreach (var c in Posts) c.IsPlaying = c.Item.Key == item.Key;
        foreach (var r in Rows)
        {
            r.IsPlaying = r.Item.Key == item.Key;
            foreach (var t in r.Related) t.IsPlaying = t.Item.Key == item.Key;
        }
        Ui?.ShowPlayer(item, page);
        if (item.PostId > 0) Engine.Db.SetPlayed(item.PostId, item.TrackKey);
    }

    [RelayCommand]
    void ClosePlayer()
    {
        Playing = null;
        foreach (var c in Posts) c.IsPlaying = false;
        foreach (var r in Rows)
        {
            r.IsPlaying = false;
            foreach (var t in r.Related) t.IsPlaying = false;
        }
        Ui?.HidePlayer();
    }

    // ---------- Related tracks: read from SoundCloud only when asked, 3 first, 5 more a click ----------

    [RelayCommand]
    async Task ToggleRelated(TrackRowViewModel row)
    {
        if (!row.CanRelate) return;
        row.RelatedOpen = !row.RelatedOpen;
        if (row.RelatedOpen && row.Related.Count == 0 && !row.RelatedBusy) await MoreRelatedAsync(row, 3);
    }

    [RelayCommand]
    Task MoreRelated(TrackRowViewModel row) => MoreRelatedAsync(row, 5);

    async Task MoreRelatedAsync(TrackRowViewModel row, int count)
    {
        row.RelatedBusy = true;
        row.RelatedError = "";
        try
        {
            var (tracks, total) = await Engine.RelatedAsync(row.Row.TrackExtId!, row.Related.Count, count);
            foreach (var t in tracks)
                row.Related.Add(new RelatedTrackViewModel(t) { IsPlaying = Playing?.Key == "rel-" + t["id"]?.GetValue<string>() });
            row.RelatedTotal = total;
        }
        catch (Exception e)
        {
            row.RelatedError = e.Message;
        }
        row.RelatedBusy = false;
        row.RelatedChanged();
    }

    [RelayCommand]
    void PlayRelated(RelatedTrackViewModel t) => Play(t.Item);

    // ---------- which list columns show, and in what order (Edit Columns, or dragging a heading) ----------

    public static readonly (string Key, string Label)[] ListColumns =
    {
        ("artist", "Artist"), ("label", "Label"), ("release", "Release"), ("track", "Track"), ("duration", "Length"),
        ("year", "Year"), ("date", "Released"), ("posted", "Posted"), ("save", "Save"), ("site", "Site"),
    };
    static readonly string[] HiddenByDefault = { "year" };
    public ObservableCollection<ColumnChoice> Columns { get; } = new();
    public event Action? ColumnsChanged;
    [ObservableProperty] private bool _columnsDefault = true;

    void LoadColumns(JsonObject? prefs)
    {
        var known = ListColumns.Select(c => c.Key).ToList();
        var order = (prefs?["list_order"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(known.Contains).ToList() ?? new();
        var hidden = (prefs?["list_hidden"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(known.Contains).ToHashSet()
                     ?? HiddenByDefault.ToHashSet();
        if (hidden.Count >= known.Count) hidden.Clear();
        if (order.Count > 0 && !order.Contains("save"))                      // new: just left of Site
            order.Insert(order.Contains("site") ? order.IndexOf("site") : order.Count, "save");
        Columns.Clear();
        foreach (var key in order.Concat(known).Distinct())
        {
            var c = new ColumnChoice(key, ListColumns.First(x => x.Key == key).Label, !hidden.Contains(key));
            c.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ColumnChoice.Shown)) ColumnLayoutChanged(); };
            Columns.Add(c);
        }
        Recount();
    }

    void Recount()
    {
        var shown = Columns.Count(c => c.Shown);
        for (int i = 0; i < Columns.Count; i++)
        {
            Columns[i].CanUp = i > 0;
            Columns[i].CanDown = i < Columns.Count - 1;
            Columns[i].CanHide = !Columns[i].Shown || shown > 1;          // always keep one column
        }
        ColumnsDefault = Columns.Select(c => c.Key).SequenceEqual(ListColumns.Select(c => c.Key))
                         && Columns.All(c => c.Shown != HiddenByDefault.Contains(c.Key));
    }

    void ColumnLayoutChanged()
    {
        Recount();
        SavePrefs();
        ColumnsChanged?.Invoke();
    }

    [RelayCommand]
    void MoveColumnUp(ColumnChoice c) => MoveColumn(c.Key, Columns.IndexOf(c) - 1);

    [RelayCommand]
    void MoveColumnDown(ColumnChoice c) => MoveColumn(c.Key, Columns.IndexOf(c) + 1);

    /// <summary>Move a column to a place in the order (also used when a heading is dragged in the list).</summary>
    public void MoveColumn(string key, int to)
    {
        var c = Columns.FirstOrDefault(x => x.Key == key);
        if (c == null || to < 0 || to >= Columns.Count || Columns.IndexOf(c) == to) return;
        Columns.Move(Columns.IndexOf(c), to);
        ColumnLayoutChanged();
    }

    [RelayCommand]
    void ResetColumns()
    {
        LoadColumns(null);
        SavePrefs();
        ColumnsChanged?.Invoke();
    }

    [RelayCommand]
    static void Open(string? url)
    {
        if (!string.IsNullOrEmpty(url)) Desktop.Open(url);
    }

    [RelayCommand]
    void ToggleHiddenCard(PostCardViewModel card)
    {
        var hide = !card.IsHidden;
        if (!Engine.Db.SetHidden(card.Post.Id, hide)) return;
        HiddenCount = Engine.Db.GetFacets().Hidden;
        if (ShowHidden) card.IsHidden = hide;
        else
        {
            Posts.Remove(card);
            _offset = Math.Max(0, _offset - 1);
            if (Posts.Count == 0) Reload();
        }
    }

    [RelayCommand]
    void ToggleHiddenRow(TrackRowViewModel row)
    {
        var hide = !row.Row.Hidden;
        // One track of a release on its own; a release of one track is hidden whole.
        if (!Engine.Db.SetTrackHidden(row.Row.PostId, row.Row.TrackKey, hide)) return;
        HiddenCount = Engine.Db.GetFacets().Hidden;
        Reload();
    }

    /// <summary>"Hide release" beside a release's name in the list: every track of it goes.</summary>
    [RelayCommand]
    void HideReleaseRow(TrackRowViewModel row)
    {
        if (!Engine.Db.SetHidden(row.Row.PostId, true)) return;
        HiddenCount = Engine.Db.GetFacets().Hidden;
        Reload();
    }

    [RelayCommand]
    void TogglePlayedRow(TrackRowViewModel row)
    {
        var played = !row.IsPlayed;
        Engine.Db.SetPlayed(row.Row.PostId, row.Row.TrackKey, played);
        row.IsPlayed = played;
    }

    [RelayCommand]
    async Task OpenTrackedArtists()
    {
        if (Ui != null) await Ui.ShowTrackedArtistsAsync();
    }

    [RelayCommand]
    async Task OpenLinkFinder()
    {
        if (Ui != null) await Ui.ShowLinkFinderAsync();
    }

    // ---------- the purchase list ----------
    // Its button counts the saved items not owned yet. Bandcamp Friday (midnight to midnight Pacific time):
    // a yellow border in the three days before, all green on the day.

    [ObservableProperty] private int _purchaseCount;
    [ObservableProperty] private string _purchaseTip = "";
    [ObservableProperty] private bool _fridaySoon;
    [ObservableProperty] private bool _fridayToday;
    public bool HasPurchases => PurchaseCount > 0;
    public string PurchaseBadge => PurchaseCount > 99 ? "99+" : PurchaseCount.ToString();
    partial void OnPurchaseCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPurchases));
        OnPropertyChanged(nameof(PurchaseBadge));
    }
    bool _readingFridays;

    /// <summary>The words about the next Bandcamp Friday, or "" when no date is known.</summary>
    public string FridayText(DateTime? utcNow = null)
    {
        var next = PurchaseList.Next(Engine.PurchaseList.Fridays(), utcNow ?? Clock());
        if (next is not { } n) return "";
        var label = DateOnly.ParseExact(n.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            .ToString("dddd, MMMM d", System.Globalization.CultureInfo.CurrentCulture);
        return n.Days == 0
            ? "Today is Bandcamp Friday: Bandcamp waives its share, so more of what you pay goes to the artist and label (until midnight Pacific time)."
            : $"The next Bandcamp Friday is {label}{(n.Days == 1 ? " (tomorrow)" : n.Days <= 3 ? $" (in {n.Days} days)" : "")}: Bandcamp waives its share that day.";
    }

    /// <summary>The time now (tests set it to see the Bandcamp Friday states).</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public void RefreshPurchaseList()
    {
        try
        {
            PurchaseCount = Engine.PurchaseList.Count();
            var next = PurchaseList.Next(Engine.PurchaseList.Fridays(), Clock());
            FridayToday = next is { Days: 0 };
            FridaySoon = next is { Days: >= 1 and <= 3 };
            var friday = FridayText();
            PurchaseTip = (PurchaseCount > 0 ? $"{PurchaseCount} saved to buy" : "Bandcamp tracks and releases you save from the feed, to buy later")
                          + (friday.Length > 0 ? "\n" + friday : "");
            if (!_readingFridays && Engine.PurchaseList.FridaysStale())
            {
                _readingFridays = true;                       // the dates from isitbandcampfriday.com, once a day
                _ = Task.Run(async () =>
                {
                    try { await Engine.PurchaseList.ReadFridaysAsync(); } catch (Exception) { }
                    _readingFridays = false;
                });
            }
        }
        catch (Exception) { }                                // the database is closing (the app is shutting down)
    }

    [RelayCommand]
    async Task OpenPurchaseList()
    {
        if (Ui != null) await Ui.ShowPurchaseListAsync();
    }

    PurchaseItem EntryFor(PostCardViewModel c) => new()
    {
        Url = c.Post.Url, Title = c.Post.Title, Artist = string.IsNullOrEmpty(c.Post.Author) ? c.Post.Artist : c.Post.Author,
        Kind = c.Post.Kind == "track" ? "track" : "release", Image = c.Post.Image ?? "", PostId = c.Post.Id, PostUrl = c.Post.Url,
    };

    PurchaseItem EntryFor(TrackRowViewModel r) => new()
    {
        Url = r.Row.Url, Title = r.Row.Track.Length > 0 ? r.Row.Track : r.Row.Release.Length > 0 ? r.Row.Release : r.Row.PostTitle,
        Artist = r.Row.Artist, Release = r.Row.Release, Kind = r.Row.Track.Length > 0 ? "track" : "release",
        Image = r.Row.Image ?? "", PostId = r.Row.PostId, PostUrl = r.Row.PostUrl,
    };

    /// <summary>Save a Bandcamp card or list row to the purchase list, or take it off. Something you own
    /// (and haven't saved) can't be saved: its button says Owned.</summary>
    void ToggleSave(ISaveable it, PurchaseItem entry)
    {
        if (it.IsOwned && !it.IsSaved) return;
        try
        {
            if (it.IsSaved) Engine.PurchaseList.Remove(entry.Url);
            else Engine.PurchaseList.Add(entry);
        }
        catch (ArgumentException e) { Error = e.Message; return; }
        MarkSaved(entry.Url, !it.IsSaved);
        RefreshPurchaseList();
    }

    [RelayCommand]
    void ToggleSaveCard(PostCardViewModel c) => ToggleSave(c, EntryFor(c));

    [RelayCommand]
    void ToggleSaveRow(TrackRowViewModel r) => ToggleSave(r, EntryFor(r));

    /// <summary>Every card and row with this link follows (after a save here or in the purchase list).</summary>
    public void MarkSaved(string url, bool saved)
    {
        var key = PurchaseList.Canon(url);
        foreach (var c in Posts.Where(c => PurchaseList.Canon(c.Post.Url) == key)) c.IsSaved = saved;
        foreach (var r in Rows.Where(r => PurchaseList.Canon(r.Row.Url) == key)) r.IsSaved = saved;
    }

    /// <summary>After the purchase list changed: the cards and rows follow it.</summary>
    public void SyncSaved()
    {
        var keep = Engine.PurchaseList.SavedKeys();
        foreach (var c in Posts) c.IsSaved = keep.Contains(PurchaseList.Canon(c.Post.Url));
        foreach (var r in Rows) r.IsSaved = keep.Contains(PurchaseList.Canon(r.Row.Url));
        RefreshPurchaseList();
    }

    [RelayCommand]
    async Task OpenSettings()
    {
        if (Ui != null) await Ui.ShowSettingsAsync();
    }

    /// <summary>After Tracked Artists or Settings saved something: the buttons, menus and feed follow.</summary>
    public void SitesOrArtistsChanged()
    {
        RebuildChips();
        LoadArtists();
        LoadFacets();
        Reload();
        UpdateStatus();
    }
}
