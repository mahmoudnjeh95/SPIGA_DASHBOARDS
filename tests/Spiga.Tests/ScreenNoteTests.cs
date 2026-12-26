using Spiga.UI.Services;

namespace Spiga.Tests;

public class ScreenNoteTests
{
    [Fact]
    public void A_long_note_is_cut_in_parts_and_nothing_is_lost()
    {
        var note = string.Join(" ", Enumerable.Range(1, 160).Select(i => "mot" + i));
        var pages = ScreenNote.Pages(note);
        Assert.True(pages.Count > 1);
        Assert.Equal(note, string.Join(" ", pages).Replace('\n', ' '));
        Assert.All(pages, p => Assert.True(p.Split('\n').Length <= ScreenNote.LinesPerPage && p.Split('\n').All(l => l.Length <= ScreenNote.LineLength)));
    }

    [Fact]
    public void A_short_note_and_an_endless_word()
    {
        Assert.Equal("Réunion à 14 h", Assert.Single(ScreenNote.Pages(" Réunion à 14 h \n")));
        Assert.Equal(200, ScreenNote.Pages(new string('x', 200)).Sum(p => p.Count(c => c == 'x')));
        Assert.Equal("", Assert.Single(ScreenNote.Pages(null)));
    }
}
