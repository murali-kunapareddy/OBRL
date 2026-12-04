using Microsoft.EntityFrameworkCore;
using Obrl.Web.Data;
using Obrl.Web.Domain;

namespace Obrl.Web.Services;

/// <summary>
/// One author or publisher in the library's side filters. <see cref="Key"/> goes in the link (the English author name,
/// or the publisher id), <see cref="Name"/> is what the member sees, and <see cref="Names"/> holds every spelling and
/// translation, so a search in any language finds it.
/// </summary>
public sealed record FacetItem(string Key, string Name, int Count, IReadOnlyList<string> Names)
{
    public bool Matches(string text) => Names.Any(n => n.Contains(text, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Authors and publishers of the books a member can see, with book counts, for the library's side filters.</summary>
public static class LibraryFacets
{
    /// <summary>How many authors and publishers the side lists show before the member searches.</summary>
    public const int Top = 25;

    /// <summary>A search shorter than this filters the top list on the page; from this length on it searches every name.</summary>
    public const int MinSearchLength = 3;

    /// <summary>The form an author name is compared in. The database filter uses the same rule: trimmed and upper case.</summary>
    public static string AuthorKey(string author) => author.Trim().ToUpperInvariant();

    /// <summary>Books by this author (any letter case), as the library filter applies it.</summary>
    public static IQueryable<Book> ByAuthor(IQueryable<Book> books, string author)
    {
        var key = AuthorKey(author);
        return books.Where(b => b.Author != null && b.Author.Trim().ToUpper() == key);
    }

    public static async Task<List<FacetItem>> AuthorsAsync(ObrlDbContext db, IQueryable<Book> visible, CancellationToken ct)
    {
        var books = await visible.Where(b => b.Author != null && b.Author.Trim() != "")
            .Select(b => new { b.Id, Author = b.Author! }).ToListAsync(ct);
        var translations = await db.BookTranslations.AsNoTracking()
            .Where(t => t.Author != null && t.Author.Trim() != "" && visible.Any(b => b.Id == t.BookId))
            .Select(t => new { t.BookId, t.Language, Author = t.Author! }).ToListAsync(ct);
        return BuildAuthors(books.Select(b => (b.Id, b.Author)).ToList(),
            translations.Select(t => (t.BookId, t.Language, t.Author)).ToList(), BookText.CurrentLanguage);
    }

    /// <summary>
    /// Groups books by author (letter case and outer spaces ignored). The link uses the English spelling most books
    /// have; the shown name is the author name entered in <paramref name="language"/> when there is one.
    /// </summary>
    public static List<FacetItem> BuildAuthors(IReadOnlyList<(Guid BookId, string Author)> books,
        IReadOnlyList<(Guid BookId, string Language, string Author)> translations, string? language)
    {
        var byBook = translations.ToLookup(t => t.BookId);
        return books
            .GroupBy(b => AuthorKey(b.Author))
            .Select(g =>
            {
                var english = MostCommon(g.Select(b => b.Author.Trim()));
                var translated = g.SelectMany(b => byBook[b.BookId]).ToList();
                var shown = language is null ? null
                    : MostCommonOrNull(translated.Where(t => t.Language == language).Select(t => t.Author.Trim()));
                var names = g.Select(b => b.Author.Trim()).Concat(translated.Select(t => t.Author.Trim()))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return new FacetItem(english, shown ?? english, g.Count(), names);
            })
            .OrderByDescending(a => a.Count).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static async Task<List<FacetItem>> PublishersAsync(ObrlDbContext db, IQueryable<Book> visible, CancellationToken ct)
    {
        var counts = await visible.Where(b => b.PublisherId != null).GroupBy(b => b.PublisherId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(ct);
        var ids = counts.Select(c => c.Id).ToList();
        var publishers = await db.Publishers.AsNoTracking().Include(p => p.Translations)
            .Where(p => ids.Contains(p.Id)).ToListAsync(ct);
        return BuildPublishers(publishers, counts.ToDictionary(c => c.Id, c => c.Count), BookText.CurrentLanguage);
    }

    public static List<FacetItem> BuildPublishers(IEnumerable<Publisher> publishers, IReadOnlyDictionary<int, int> counts, string? language) =>
        publishers.Where(p => counts.GetValueOrDefault(p.Id) > 0)
            .Select(p => new FacetItem(p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), PublisherText.Pick(p, language),
                counts[p.Id], [p.Name, .. p.Translations.Select(t => t.Name)]))
            .OrderByDescending(p => p.Count).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    /// <summary>Every item containing <paramref name="text"/> when it is long enough, otherwise the top of the list.</summary>
    public static List<FacetItem> Search(List<FacetItem> all, string? text)
    {
        var q = text?.Trim() ?? "";
        return q.Length < MinSearchLength ? all.Take(Top).ToList() : all.Where(i => i.Matches(q)).ToList();
    }

    /// <summary>The top of the list, with the chosen item added at the start when it is further down.</summary>
    public static List<FacetItem> TopWith(List<FacetItem> all, FacetItem? chosen)
    {
        var top = all.Take(Top).ToList();
        if (chosen is not null && !top.Contains(chosen)) top.Insert(0, chosen);
        return top;
    }

    private static string MostCommon(IEnumerable<string> names) => MostCommonOrNull(names)!;

    private static string? MostCommonOrNull(IEnumerable<string> names) =>
        names.GroupBy(n => n, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key).FirstOrDefault();
}
