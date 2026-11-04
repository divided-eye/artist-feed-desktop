using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ArtistFeed.Core;

/// <summary>One saved track or release on the purchase list.</summary>
public sealed class PurchaseItem
{
    public string Url { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Release { get; init; } = "";
    public string Kind { get; init; } = "release";         // "track" or "release"
    public string Image { get; init; } = "";
    public long? PostId { get; init; }
    public string PostUrl { get; init; } = "";
    public string AddedAt { get; init; } = "";
    public string Owned { get; set; } = "";                 // "yes", "part" or ""
    public int OwnedTracks { get; set; }
    public int AllTracks { get; set; }
}

/// <summary>The purchase list: Bandcamp tracks and releases saved from the feed to buy later, and whether
/// each one (or anything in the feed) is already in your Bandcamp purchases ("Owned"), as in the web version.
/// <para>Owned is worked out from the purchases Link Finder reads: the same link (the track or release itself
/// was bought), or, for a track, its release's link or the same track title by the same artist (or on the
/// same Bandcamp page) in a release you bought. That covers a single track in the feed from an album you
/// bought, also when the album was sold on a label's page. Titles keep their version tags, so someone's
/// remix is not taken for the original. A release is owned when its link was bought or every one of its
/// tracks is owned, and partly owned when only some are.</para></summary>
public sealed class PurchaseList(Db db, Func<HttpClient> makeClient)
{
    /// <summary>A link tidied for comparing: https, lower-case host, no query, fragment or trailing slash.</summary>
    public static string Canon(string? url)
    {
        var text = (url ?? "").Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Host.Length == 0) return text.ToLowerInvariant();
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        return $"https://{host}{u.AbsolutePath.TrimEnd('/')}";
    }

    static string Host(string? url) => Uri.TryCreate(Canon(url), UriKind.Absolute, out var u) ? u.Host : "";

    /// <summary>(artist, title) pairs a track may be written as: label pages often title tracks "Artist - Title".</summary>
    static IEnumerable<(string A, string T)> Titles(string? artist, string? title)
    {
        var all = new List<(string, string)> { (artist ?? "", title ?? "") };
        var dash = (title ?? "").IndexOf(" - ", StringComparison.Ordinal);
        if (dash >= 0 && title![(dash + 3)..].Trim().Length > 0) all.Add((title[..dash], title[(dash + 3)..]));
        foreach (var (a, t) in all)
            if (Names.Plain(t).Length > 0) yield return (Names.Plain(a), Names.Plain(t));
    }

    sealed record Index(HashSet<string> Urls, HashSet<(string, string)> ByArtist, HashSet<(string, string)> ByHost, bool Any);
    (string?, long, long)? _stamp;
    Index? _index;
    readonly object _lock = new();

    /// <summary>What you own, read again whenever the purchases change.</summary>
    Index Owned()
    {
        var mark = db.Query("SELECT (SELECT COUNT(*) FROM collection_items) AS i, (SELECT COUNT(*) FROM collection_tracks) AS t")[0];
        var stamp = (db.KvGet("collection_synced_at"), mark.L("i"), mark.L("t"));
        lock (_lock)
        {
            if (_stamp == stamp && _index != null) return _index;
            var urls = new HashSet<string>();
            var byArtist = new HashSet<(string, string)>();
            var byHost = new HashSet<(string, string)>();
            var items = db.Query("SELECT key, title, band, url, kind FROM collection_items");
            var hosts = new Dictionary<string, string>();
            var bands = new Dictionary<string, string>();
            foreach (var it in items)
            {
                var key = it.S("key") ?? "";
                urls.Add(Canon(it.S("url")));
                hosts[key] = Host(it.S("url"));
                bands[key] = it.S("band") ?? "";
                if (it.S("kind") == "t")                       // a single track bought on its own
                    foreach (var (a, t) in Titles(it.S("band"), it.S("title"))) { byArtist.Add((a, t)); byHost.Add((hosts[key], t)); }
            }
            foreach (var tr in db.Query("SELECT item_key, title, artist FROM collection_tracks"))
            {
                var key = tr.S("item_key") ?? "";
                foreach (var artist in new[] { tr.S("artist") ?? "", bands.GetValueOrDefault(key, "") }.Where(x => x.Length > 0).Distinct())
                    foreach (var p in Titles(artist, tr.S("title"))) byArtist.Add(p);
                foreach (var (_, t) in Titles("", tr.S("title"))) byHost.Add((hosts.GetValueOrDefault(key, ""), t));
            }
            _stamp = stamp;
            return _index = new Index(urls, byArtist, byHost, items.Count > 0);
        }
    }

    bool TrackOwned(string? url, string? postUrl, string? artist, string? title, Index ix)
    {
        if (!ix.Any) return false;
        if (ix.Urls.Contains(Canon(url)) || (!string.IsNullOrEmpty(postUrl) && ix.Urls.Contains(Canon(postUrl)))) return true;
        var host = Host(string.IsNullOrEmpty(postUrl) ? url : postUrl);
        return Titles(artist, title).Any(p => ix.ByArtist.Contains(p) || ix.ByHost.Contains((host, p.T)));
    }

    (string State, int Owned, int All) ReleaseOwned(string url, string artist, List<(string A, string T, string? U)> tracks, Index ix)
    {
        if (!ix.Any) return ("", 0, tracks.Count);
        if (ix.Urls.Contains(Canon(url))) return ("yes", tracks.Count, tracks.Count);
        var n = tracks.Count(t => TrackOwned(t.U ?? url, url, t.A.Length > 0 ? t.A : artist, t.T, ix));
        return (tracks.Count > 0 && n == tracks.Count ? "yes" : n > 0 ? "part" : "", n, tracks.Count);
    }

    Dictionary<long, List<(string, string, string?)>> PostTracks(IEnumerable<long> ids)
    {
        var all = ids.Distinct().ToList();
        var outp = new Dictionary<long, List<(string, string, string?)>>();
        for (int i = 0; i < all.Count; i += 500)
        {
            var part = all.Skip(i).Take(500).Cast<object?>().ToArray();
            foreach (var r in db.Query("SELECT t.post_id, t.title, COALESCE(t.artist, p.author, '') AS artist, t.url FROM tracks t " +
                                       $"JOIN posts p ON p.id=t.post_id WHERE t.post_id IN ({string.Join(",", part.Select(_ => "?"))}) ORDER BY t.position", part))
            {
                var id = r.L("post_id");
                if (!outp.TryGetValue(id, out var list)) outp[id] = list = new();
                list.Add((r.S("artist") ?? "", r.S("title") ?? "", r.S("url")));
            }
        }
        return outp;
    }

    public HashSet<string> SavedKeys() => db.Query("SELECT key FROM purchase_list").Select(r => r.S("key") ?? "").ToHashSet();

    /// <summary>Cards: Saved, and Owned ("yes", "part" or "") with how many of the tracks.</summary>
    public void Annotate(List<FeedPost> posts)
    {
        var bc = posts.Where(p => p.Source == "bandcamp").ToList();
        if (bc.Count == 0) return;
        var ix = Owned();
        var saved = SavedKeys();
        var tracks = ix.Any ? PostTracks(bc.Select(p => p.Id)) : new();
        foreach (var p in bc)
        {
            var artist = string.IsNullOrEmpty(p.Author) ? p.Artist : p.Author;
            var (state, n, m) = ReleaseOwned(p.Url, artist, tracks.GetValueOrDefault(p.Id) ?? new(), ix);
            p.Owned = state; p.OwnedTracks = n; p.AllTracks = m;
            p.Saved = saved.Contains(Canon(p.Url));
        }
    }

    /// <summary>List rows (one per track): Saved and Owned.</summary>
    public void Annotate(List<TrackRow> rows)
    {
        var bc = rows.Where(r => r.Source == "bandcamp").ToList();
        if (bc.Count == 0) return;
        var ix = Owned();
        var saved = SavedKeys();
        foreach (var r in bc)
        {
            r.Owned = r.Track.Length > 0
                ? TrackOwned(r.Url, r.PostUrl, r.Artist, r.Track, ix)
                : ReleaseOwned(r.PostUrl.Length > 0 ? r.PostUrl : r.Url, r.Artist, new(), ix).State == "yes";   // a release with no track list
            r.Saved = saved.Contains(Canon(r.Url));
        }
    }

    // ---------- the list itself ----------

    /// <summary>Everything saved, newest first, each with whether it is owned now.</summary>
    public List<PurchaseItem> Items()
    {
        var rows = db.Query("SELECT * FROM purchase_list ORDER BY added_at DESC, rowid DESC");
        var ix = Owned();
        var tracks = ix.Any ? PostTracks(rows.Where(r => r.S("kind") == "release" && r.LN("post_id") != null).Select(r => r.L("post_id"))) : new();
        var list = new List<PurchaseItem>();
        foreach (var r in rows)
        {
            var it = new PurchaseItem
            {
                Url = r.S("url") ?? "", Title = r.S("title") ?? "", Artist = r.S("artist") ?? "", Release = r.S("release") ?? "",
                Kind = r.S("kind") ?? "release", Image = r.S("image") ?? "", PostId = r.LN("post_id"), PostUrl = r.S("post_url") ?? "",
                AddedAt = r.S("added_at") ?? "",
            };
            if (it.Kind == "track") it.Owned = TrackOwned(it.Url, it.PostUrl, it.Artist, it.Title, ix) ? "yes" : "";
            else
            {
                var (state, n, m) = ReleaseOwned(it.Url, it.Artist, it.PostId is { } id ? tracks.GetValueOrDefault(id) ?? new() : new(), ix);
                it.Owned = state; it.OwnedTracks = n; it.AllTracks = m;
            }
            list.Add(it);
        }
        return list;
    }

    public void Add(PurchaseItem item)
    {
        var key = Canon(item.Url);
        if (!key.StartsWith("https://", StringComparison.Ordinal) || (!key.Contains("bandcamp.com", StringComparison.Ordinal) && item.PostId == null))
            throw new ArgumentException("Only Bandcamp links can be saved.");          // a feed post may use its own domain
        db.Execute("INSERT INTO purchase_list(key, url, title, artist, release, kind, image, post_id, post_url, added_at) " +
                   "VALUES(?,?,?,?,?,?,?,?,?,?) ON CONFLICT(key) DO UPDATE SET title=excluded.title, artist=excluded.artist," +
                   " release=excluded.release, image=excluded.image",
                   key, item.Url.Trim(), item.Title.Length > 0 ? item.Title : item.Url, item.Artist, item.Release,
                   item.Kind == "track" ? "track" : "release", item.Image, item.PostId, item.PostUrl, Db.Now());
    }

    public void Remove(string url) => db.Execute("DELETE FROM purchase_list WHERE key=?", Canon(url));

    public int RemoveOwned()
    {
        var gone = Items().Where(i => i.Owned == "yes").Select(i => Canon(i.Url)).ToList();
        foreach (var key in gone) db.Execute("DELETE FROM purchase_list WHERE key=?", key);
        return gone.Count;
    }

    /// <summary>How many saved items you don't own yet (the number on the button).</summary>
    public int Count() => Items().Count(i => i.Owned != "yes");

    // ---------- Bandcamp Fridays ----------

    /// <summary>The dates Bandcamp announced (midnight to midnight Pacific time). Newer dates are read from
    /// isitbandcampfriday.com once a day; these are used until then, and if the site can't be read.</summary>
    public static readonly string[] KnownFridays = { "2026-02-06", "2026-03-06", "2026-05-01", "2026-08-07", "2026-09-04", "2026-10-02",
                                                     "2026-11-06", "2026-12-04" };
    public const string FridaysUrl = "https://isitbandcampfriday.com/";
    static readonly string[] Months = { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };

    /// <summary>Fridays mentioned on a page, as ISO dates: "2026-11-06", or "November 6, 2026" / "Nov 6" (a date with
    /// no year is taken as the next one to come). Anything not a Friday is ignored.</summary>
    public static List<string> DatesIn(string text, DateOnly today)
    {
        var found = new HashSet<(int, int, int)>();
        foreach (Match m in Regex.Matches(text, @"\b(20\d\d)-(\d\d)-(\d\d)\b"))
            found.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)));
        foreach (Match m in Regex.Matches(text, @"\b(jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec)[a-z]*\.?\s+(\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(20\d\d))?\b",
                                          RegexOptions.IgnoreCase))
        {
            var month = Array.IndexOf(Months, m.Groups[1].Value.ToLowerInvariant()[..3]) + 1;
            var day = int.Parse(m.Groups[2].Value);
            var year = m.Groups[3].Success ? int.Parse(m.Groups[3].Value)
                : (month, day).CompareTo((today.Month, today.Day)) >= 0 ? today.Year : today.Year + 1;
            found.Add((year, month, day));
        }
        var outp = new List<string>();
        foreach (var (y, mo, d) in found)
        {
            if (mo < 1 || mo > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo)) continue;
            var when = new DateOnly(y, mo, d);
            if (when.DayOfWeek == DayOfWeek.Friday) outp.Add(when.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        outp.Sort(StringComparer.Ordinal);
        return outp;
    }

    JsonObject Saved() => (Html.ParseJson(db.KvGet("bandcamp_fridays")) as JsonObject) ?? new JsonObject();

    public List<string> Fridays() => KnownFridays.Concat(Saved()["dates"] is JsonArray a ? a.Select(x => x?.ToString() ?? "") : Array.Empty<string>())
        .Where(x => x.Length == 10).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();

    public bool FridaysStale() => string.CompareOrdinal(Saved()["at"]?.ToString() ?? "",
        DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)) < 0;

    /// <summary>Read the dates from isitbandcampfriday.com (at most once a day; failures wait a day too).</summary>
    public async Task ReadFridaysAsync(CancellationToken ct = default)
    {
        var dates = (Saved()["dates"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? new();
        try
        {
            using var client = makeClient();
            var text = await client.GetStringAsync(FridaysUrl, ct);
            dates = dates.Concat(DatesIn(text, DateOnly.FromDateTime(DateTime.UtcNow))).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        db.KvSet("bandcamp_fridays", new JsonObject { ["dates"] = new JsonArray(dates.Select(d => (JsonNode?)d).ToArray()), ["at"] = Db.Now() }.ToJsonString());
    }

    /// <summary>The next Bandcamp Friday from today (Pacific time): its date, and how many days away (0 on the day).</summary>
    public static (string Date, int Days)? Next(IEnumerable<string> dates, DateTime utcNow)
    {
        var today = PacificDay(utcNow);
        var next = dates.Where(d => string.CompareOrdinal(d, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) >= 0)
            .OrderBy(d => d, StringComparer.Ordinal).FirstOrDefault();
        if (next == null) return null;
        return (next, DateOnly.ParseExact(next, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber - today.DayNumber);
    }

    static DateOnly PacificDay(DateTime utcNow)
    {
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"); }
        catch (Exception) { zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); }
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone));
    }
}
