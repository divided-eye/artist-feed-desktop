using ArtistFeed.Core;
using Xunit;

namespace ArtistFeed.Tests;

/// <summary>The purchase list and what you own (the web version's tests), and the Bandcamp Friday dates.</summary>
public class PurchaseListTests
{
    /// <summary>An artist with four Bandcamp posts: an album, a single from it, someone's remix, and an EP.</summary>
    internal static (long Album, long Single, long Remix, long Ep) Seed(Db db)
    {
        var now = Db.Now();
        var artist = db.Execute("INSERT INTO artists(name, created_at) VALUES('Owner Test', ?)", now);
        var acc = db.Execute("INSERT INTO accounts(artist_id, source, handle, url, last_checked) VALUES(?, 'bandcamp', 'ownertest', 'https://ownertest.bandcamp.com', ?)", artist, now);
        long Post(string title, string url, string kind, string when, params (string T, string U)[] tracks)
        {
            var id = db.Execute("INSERT INTO posts(account_id, external_id, title, url, kind, author, first_seen, published_at, detailed) VALUES(?,?,?,?,?,?,?,?,1)",
                                acc, url, title, url, kind, "Owner Test", now, when);
            for (int i = 0; i < tracks.Length; i++)
                db.Execute("INSERT INTO tracks(post_id, position, title, url, duration) VALUES(?,?,?,?,200)", id, i + 1, tracks[i].T, tracks[i].U);
            return id;
        }
        return (Post("Whole Thing", "https://ownertest.bandcamp.com/album/whole-thing", "album", "2026-10-01",
                     ("Opener", "https://ownertest.bandcamp.com/track/opener"), ("Closer", "https://ownertest.bandcamp.com/track/closer")),
                Post("Closer", "https://ownertest.bandcamp.com/track/closer-single", "track", "2026-10-02", ("Closer", "https://ownertest.bandcamp.com/track/closer-single")),
                Post("Closer (Someone Remix)", "https://ownertest.bandcamp.com/track/closer-remix", "track", "2026-10-03",
                     ("Closer (Someone Remix)", "https://ownertest.bandcamp.com/track/closer-remix")),
                Post("Other EP", "https://ownertest.bandcamp.com/album/other-ep", "album", "2026-10-04",
                     ("One", "https://ownertest.bandcamp.com/track/one"), ("Two", "https://ownertest.bandcamp.com/track/two")));
    }

    /// <summary>Bought: the album on a label's page, and one track of the EP on its own.</summary>
    internal static void Buy(Db db)
    {
        db.Execute("INSERT INTO collection_items(key, fan, title, band, url, kind) VALUES('a901','me','Whole Thing','Some Label','https://somelabel.bandcamp.com/album/whole-thing','a')");
        db.Execute("INSERT INTO collection_tracks(item_key, position, title, artist) VALUES('a901',1,'Opener','Owner Test'),('a901',2,'Closer','Owner Test')");
        db.Execute("INSERT INTO collection_items(key, fan, title, band, url, kind) VALUES('t902','me','One','Owner Test','https://ownertest.bandcamp.com/track/one','t')");
    }

    [Fact]
    public void Owned_tracks_and_releases_and_the_list()
    {
        using var app = new TestApp();
        var db = app.Engine.Db;
        var pl = app.Engine.PurchaseList;
        var (album, single, remix, ep) = Seed(db);
        Dictionary<long, FeedPost> Cards()
        {
            var posts = app.Feed();
            pl.Annotate(posts);
            return posts.ToDictionary(p => p.Id);
        }
        Assert.All(new[] { album, single, remix, ep }, id => Assert.Equal("", Cards()[id].Owned));        // nothing bought yet
        Buy(db);
        var c = Cards();
        Assert.Equal(("yes", "yes"), (c[album].Owned, c[single].Owned));        // the single is on the album bought
        Assert.Equal("", c[remix].Owned);                                       // someone's remix is another track
        Assert.Equal(("part", 1, 2), (c[ep].Owned, c[ep].OwnedTracks, c[ep].AllTracks));
        var rows = app.Tracks();
        pl.Annotate(rows);
        var byUrl = rows.ToDictionary(r => r.Url);
        Assert.True(byUrl["https://ownertest.bandcamp.com/track/opener"].Owned);
        Assert.True(byUrl["https://ownertest.bandcamp.com/track/one"].Owned);
        Assert.False(byUrl["https://ownertest.bandcamp.com/track/two"].Owned);

        // the list: a track and a release; the count is what isn't owned yet
        pl.Add(new PurchaseItem { Url = "https://ownertest.bandcamp.com/track/two?from=feed", Title = "Two", Artist = "Owner Test", Kind = "track",
                                  PostId = ep, PostUrl = "https://ownertest.bandcamp.com/album/other-ep" });
        pl.Add(new PurchaseItem { Url = "https://ownertest.bandcamp.com/album/whole-thing", Title = "Whole Thing", Artist = "Owner Test", PostId = album });
        var items = pl.Items().ToDictionary(i => i.Title);
        Assert.Equal(("https://ownertest.bandcamp.com/track/two?from=feed", ""), (items["Two"].Url, items["Two"].Owned));
        Assert.Equal("yes", items["Whole Thing"].Owned);
        Assert.Equal(1, pl.Count());
        rows = app.Tracks();
        pl.Annotate(rows);
        Assert.True(rows.Single(r => r.Url == "https://ownertest.bandcamp.com/track/two").Saved);
        Assert.Throws<ArgumentException>(() => pl.Add(new PurchaseItem { Url = "https://example.com/x", Title = "x" }));
        pl.RemoveOwned();
        Assert.Equal(new[] { "Two" }, pl.Items().Select(i => i.Title));
        pl.Remove("https://ownertest.bandcamp.com/track/two/");
        Assert.Empty(pl.Items());
    }

    [Fact]
    public void Bandcamp_friday_dates()
    {
        var page = "The next Bandcamp Friday is Friday, November 6, 2026, then Dec 4. Updated 2026-11-02.";
        Assert.Equal(new[] { "2026-11-06", "2026-12-04" }, PurchaseList.DatesIn(page, new DateOnly(2026, 11, 4)));   // only Fridays count
        var dates = new[] { "2026-10-02", "2026-11-06", "2026-12-04" };
        Assert.Equal(("2026-11-06", 2), PurchaseList.Next(dates, new DateTime(2026, 11, 4, 18, 0, 0, DateTimeKind.Utc)));
        // late on Thursday in California is already Friday in UTC: still a day to go
        Assert.Equal(("2026-11-06", 1), PurchaseList.Next(dates, new DateTime(2026, 11, 6, 6, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(("2026-11-06", 0), PurchaseList.Next(dates, new DateTime(2026, 11, 6, 20, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(("2026-12-04", 27), PurchaseList.Next(dates, new DateTime(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc)));
        using var app = new TestApp();
        Assert.Contains("2026-11-06", app.Engine.PurchaseList.Fridays());
    }
}
