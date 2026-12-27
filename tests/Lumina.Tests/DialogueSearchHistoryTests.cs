using Lumina.Subtitles;
using Xunit;

namespace Lumina.Tests;

public class DialogueSearchHistoryTests
{
    [Fact]
    public void AddPutsNewestFirstAndMovesRepeatsToFront()
    {
        var list = DialogueSearchHistory.Add(new[] { "calm down", "hey" }, "  calm down  ");
        Assert.Equal(new[] { "calm down", "hey" }, list);
        list = DialogueSearchHistory.Add(list, "where are you");
        Assert.Equal(new[] { "where are you", "calm down", "hey" }, list);
    }

    [Fact]
    public void AddDedupesByFoldedText()
    {
        var list = DialogueSearchHistory.Add(new[] { "cafe" }, "Café");
        Assert.Equal(new[] { "Café" }, list);
        // Arabic ي/ك typed again as Persian ی/ک is the same search.
        list = DialogueSearchHistory.Add(new[] { "ميخوام" }, "میخوام");
        Assert.Equal(new[] { "میخوام" }, list);
    }

    [Fact]
    public void AddIgnoresBlankAndCapsAtMax()
    {
        var many = Enumerable.Range(0, 30).Select(i => "line " + i).ToList();
        var list = DialogueSearchHistory.Add(many, "   ");
        Assert.Equal(DialogueSearchHistory.Max, list.Count);
        list = DialogueSearchHistory.Add(list, "newest");
        Assert.Equal(DialogueSearchHistory.Max, list.Count);
        Assert.Equal("newest", list[0]);
    }

    [Fact]
    public void RemoveDropsOnlyThatEntry()
    {
        var list = DialogueSearchHistory.Remove(new[] { "one", "two", "three" }, "two");
        Assert.Equal(new[] { "one", "three" }, list);
        Assert.Equal(new[] { "one", "three" }, DialogueSearchHistory.Remove(list, "missing"));
    }

    [Fact]
    public void SerializeRoundTripsAndCorruptReadsEmpty()
    {
        var list = new List<string> { "آروم باش", "calm down" };
        Assert.Equal(list, DialogueSearchHistory.Deserialize(DialogueSearchHistory.Serialize(list)));
        Assert.Empty(DialogueSearchHistory.Deserialize(null));
        Assert.Empty(DialogueSearchHistory.Deserialize(""));
        Assert.Empty(DialogueSearchHistory.Deserialize("not json"));
        Assert.Empty(DialogueSearchHistory.Deserialize("{\"a\":1}"));
        // Blank and duplicate stored entries are cleaned, not trusted.
        Assert.Equal(new[] { "hey" }, DialogueSearchHistory.Deserialize("[\" hey \", \"\", \"HEY\"]"));
    }
}
