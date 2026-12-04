using Obrl.Web.Domain;
using Obrl.Web.Models;
using Obrl.Web.Services;

namespace Obrl.Tests;

public class LibraryFacetTests
{
    [Fact]
    public void Authors_group_ignoring_case_and_spaces_and_rank_by_books()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var books = new List<(Guid, string)> { (a, "Sri Sri"), (b, " sri sri "), (c, "Chalam"), (d, "Sri Sri") };
        var translations = new List<(Guid, string, string)> { (a, "te", "శ్రీశ్రీ"), (c, "kn", "ಚಲಂ") };

        var english = LibraryFacets.BuildAuthors(books, translations, null);
        Assert.Equal(["Sri Sri", "Chalam"], english.Select(x => x.Name));
        Assert.Equal([3, 1], english.Select(x => x.Count));
        Assert.Equal("Sri Sri", english[0].Key);

        var telugu = LibraryFacets.BuildAuthors(books, translations, "te");
        Assert.Equal("శ్రీశ్రీ", telugu[0].Name);
        Assert.Equal("Sri Sri", telugu[0].Key); // the link keeps the English name
        Assert.Equal("Chalam", telugu[1].Name); // no Telugu name entered: English
        Assert.True(telugu[1].Matches("ಚಲ")); // found by a name in any language
    }

    [Fact]
    public void Search_needs_three_letters_and_then_finds_every_match()
    {
        var all = Enumerable.Range(1, 40).Select(i => new FacetItem($"A{i}", $"Author {i:00}", 100 - i, [$"Author {i:00}"])).ToList();
        Assert.Equal(LibraryFacets.Top, LibraryFacets.Search(all, "Au").Count);
        Assert.Equal(40, LibraryFacets.Search(all, "aut").Count);
        Assert.Equal(["Author 30", "Author 31"], LibraryFacets.Search(all, "hor 3").Take(2).Select(x => x.Name));
    }

    [Fact]
    public void The_chosen_item_is_listed_even_when_not_in_the_top()
    {
        var all = Enumerable.Range(1, 30).Select(i => new FacetItem($"{i}", $"P{i}", 100 - i, [$"P{i}"])).ToList();
        var top = LibraryFacets.TopWith(all, all[29]);
        Assert.Equal(26, top.Count);
        Assert.Equal("30", top[0].Key);
        Assert.Equal(25, LibraryFacets.TopWith(all, all[0]).Count);
    }

    [Fact]
    public void Publishers_use_the_name_in_the_members_language_and_skip_ones_without_books()
    {
        var p1 = new Publisher { Id = 1, Name = "Visalandhra", Translations = [new() { Language = "te", Name = "విశాలాంధ్ర" }] };
        var p2 = new Publisher { Id = 2, Name = "Emesco" };
        var p3 = new Publisher { Id = 3, Name = "Nobody" };
        var list = LibraryFacets.BuildPublishers([p1, p2, p3], new Dictionary<int, int> { [1] = 2, [2] = 5 }, "te");
        Assert.Equal(["Emesco", "విశాలాంధ్ర"], list.Select(x => x.Name));
        Assert.True(list[1].Matches("visal"));
    }

    [Fact]
    public void Library_links_keep_the_other_filters()
    {
        var vm = new LibraryVm { Author = "Sri Sri", Publisher = 4 };
        Assert.Equal("/Library?category=7&author=Sri%20Sri&publisher=4", vm.CategoryLink(7));
        Assert.Equal("/Library?publisher=4&q=x&mine=true&page=2", vm.Link(null, null, 4, "x", true, 2));
        Assert.Equal("/Library", vm.Link(null, null, null));
        Assert.True(vm.IsChosenAuthor(" sri SRI"));
    }
}
