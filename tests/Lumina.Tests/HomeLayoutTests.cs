using Lumina.Library;
using Xunit;

namespace Lumina.Tests;

/// <summary>Issue #15: reorder and hide Home's rows.</summary>
public class HomeLayoutTests
{
    static readonly string[] Standard = HomeLayout.Known.Select(k => k.Id).ToArray();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense+more")]
    public void NothingSavedMeansEveryRowInTheStandardOrder(string? text)
    {
        var (order, hidden) = HomeLayout.Parse(text);
        Assert.Equal(Standard, order);
        Assert.Empty(hidden);
        Assert.True(HomeLayout.IsDefault(text));
    }

    [Fact]
    public void KeepsTheUsersOrderAndHiddenRows()
    {
        var (order, hidden) = HomeLayout.Parse("recent+favourites+-unwatched+recent+bogus");
        Assert.Equal(new[] { "recent", "favourites", "unwatched" }, order.Take(3));
        Assert.Equal(new[] { "unwatched" }, hidden);
        Assert.Equal(Standard.Length, order.Count);   // repeats and unknown names dropped, the rest added
    }

    [Fact]
    public void RowsAddedInALaterVersionAppearShownAtTheEnd()
    {
        var older = string.Join("+", Standard.Take(Standard.Length - 1).Reverse());
        var (order, hidden) = HomeLayout.Parse(older);
        Assert.Equal(Standard[^1], order[^1]);
        Assert.DoesNotContain(Standard[^1], hidden);
    }

    [Fact]
    public void FormatRoundTrips()
    {
        var order = Standard.Reverse().ToList();
        var hidden = new HashSet<string> { "favourites", "movies" };
        var text = HomeLayout.Format(order, hidden);
        Assert.Equal((order, hidden), HomeLayout.Parse(text) is var (o, h) ? (o, h) : default, new LayoutEq());
        Assert.False(HomeLayout.IsDefault(text));
        Assert.True(HomeLayout.IsDefault(HomeLayout.Format(Standard, new HashSet<string>())));
    }

    [Fact]
    public void SnapshotsRowSitsAfterRecentlyAddedAndJoinsOlderLayoutsShown()
    {
        Assert.Equal("snapshots", Standard[Array.IndexOf(Standard, "recent") + 1]);
        // A layout saved before the row existed keeps its order; Snapshots appears shown at the end.
        var older = string.Join("+", Standard.Where(id => id != "snapshots"));
        var (order, hidden) = HomeLayout.Parse(older);
        Assert.Equal(Standard.Where(id => id != "snapshots"), order.Take(order.Count - 1));
        Assert.Equal("snapshots", order[^1]);
        Assert.DoesNotContain("snapshots", hidden);
    }

    static readonly string[] StandardNav = { "home", "discover", "movies", "shows", "resume", "unwatched", "playlists", "snapshots" };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense+more")]
    public void HeaderKeepsTheStandardOrderWhenNothingWasReordered(string? text) =>
        Assert.Equal(StandardNav, HomeLayout.NavOrder(text));

    [Fact]
    public void HidingRowsAloneDoesNotMoveOrRemoveHeaderSections()
    {
        var text = HomeLayout.Format(Standard, new HashSet<string> { "snapshots", "movies" });
        Assert.Equal(StandardNav, HomeLayout.NavOrder(text));
    }

    [Fact]
    public void MovingSnapshotsDownOnHomeMovesItInTheHeader()
    {
        // The reported case: Snapshots moved below Unwatched in Customise Home.
        var order = Standard.ToList();
        order.Remove("snapshots");
        order.Insert(order.IndexOf("unwatched") + 1, "snapshots");
        Assert.Equal(
            new[] { "home", "discover", "movies", "shows", "unwatched", "snapshots", "resume", "playlists" },
            HomeLayout.NavOrder(HomeLayout.Format(order, new HashSet<string>())));
    }

    [Fact]
    public void MovingSnapshotsToTheTopPutsItRightAfterDiscover()
    {
        var order = Standard.ToList();
        order.Remove("snapshots");
        order.Insert(0, "snapshots");
        Assert.Equal(
            new[] { "home", "discover", "snapshots", "movies", "shows", "unwatched", "resume", "playlists" },
            HomeLayout.NavOrder(HomeLayout.Format(order, new HashSet<string>())));
    }

    [Fact]
    public void HiddenSharedRowStillOrdersItsHeaderSection()
    {
        var order = Standard.Reverse().ToList();
        var nav = HomeLayout.NavOrder(HomeLayout.Format(order, new HashSet<string> { "snapshots" }));
        Assert.Equal(new[] { "home", "discover", "unwatched", "snapshots", "shows", "movies", "resume", "playlists" }, nav);
    }

    [Fact]
    public void OlderLayoutWithoutSnapshotsStillGetsEveryHeaderSection()
    {
        var older = string.Join("+", Standard.Where(id => id != "snapshots").Reverse());
        var nav = HomeLayout.NavOrder(older);
        Assert.Equal(StandardNav.Length, nav.Count);
        Assert.Equal(StandardNav.OrderBy(id => id), nav.OrderBy(id => id));
        Assert.Equal("snapshots", nav[5]);   // appended at the end of the shared sections, before Resume
    }

    sealed class LayoutEq : IEqualityComparer<(List<string>, HashSet<string>)>
    {
        public bool Equals((List<string>, HashSet<string>) a, (List<string>, HashSet<string>) b) => a.Item1.SequenceEqual(b.Item1) && a.Item2.SetEquals(b.Item2);
        public int GetHashCode((List<string>, HashSet<string>) x) => 0;
    }
}
