using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Obrl.Web.Data;
using Obrl.Web.Domain;
using Obrl.Web.Models;
using Microsoft.Extensions.Localization;
using Obrl.Web.Services;

namespace Obrl.Web.Controllers;

/// <summary>Browse the category tree, search, and follow categories (a category subscription).</summary>
public class LibraryController(ObrlDbContext db, AccessService access, Lending lending, BookText bookText, ActivityLog log, TimeProvider clock, IStringLocalizer<SharedResource> L) : Controller
{
    private const int PageSize = 36;

    public async Task<IActionResult> Index(int? category, string? q, string? author, int? publisher, bool mine = false, int page = 1, CancellationToken ct = default)
    {
        var userId = AccessService.UserId(User);
        var tree = await CategoryTree.LoadAsync(db, ct);
        var current = category is int id ? tree.ById.GetValueOrDefault(id) : null;
        if (category is not null && current is null) return NotFound();
        page = Math.Max(1, page);

        var books = access.VisibleBooks(User).AsNoTracking();
        if (current is not null)
        {
            var path = current.Path;
            books = books.Where(b => b.Categories.Any(bc => bc.Category!.Path.StartsWith(path)));
        }

        // Authors and publishers in the side lists, with the books each has. Choosing one narrows the books, together with a category.
        var visible = access.VisibleBooks(User);
        var authors = await LibraryFacets.AuthorsAsync(db, visible, ct);
        var publishers = await LibraryFacets.PublishersAsync(db, visible, ct);
        author = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        var chosenAuthor = author is null ? null : authors.FirstOrDefault(a => LibraryFacets.AuthorKey(a.Key) == LibraryFacets.AuthorKey(author));
        var publisherKey = publisher?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var chosenPublisher = publisherKey is null ? null : publishers.FirstOrDefault(p => p.Key == publisherKey);
        if (author is not null) books = LibraryFacets.ByAuthor(books, author);
        if (publisher is int publisherId) books = books.Where(b => b.PublisherId == publisherId);

        var readable = access.ReadableBooks(User);
        if (mine) books = books.Where(b => readable.Any(r => r.Id == b.Id));
        var filtered = author is not null || publisher is not null;
        int? filteredTotal = filtered ? await books.CountAsync(ct) : null;

        // Sort by the title the member sees: the one in their language, or the English one.
        var lang = BookText.CurrentLanguage ?? "";
        System.Linq.Expressions.Expression<Func<Book, string>> shownTitle = b =>
            b.Translations.Where(t => t.Language == lang && t.Title != null).Select(t => t.Title).FirstOrDefault() ?? b.Title;

        IOrderedQueryable<Book> ordered;
        var search = q?.Trim();
        if (string.IsNullOrEmpty(search))
        {
            ordered = books.OrderBy(shownTitle);
        }
        else if (db.Database.IsNpgsql())
        {
            // Whole words anywhere in title, author or description (ranked), plus partial matches in title and author.
            var pattern = LikePattern(search);
            ordered = books
                .Where(b => b.SearchVector!.Matches(EF.Functions.WebSearchToTsQuery("simple", search))
                    || EF.Functions.ILike(b.Title, pattern)
                    || (b.Author != null && EF.Functions.ILike(b.Author, pattern))
                    // Details entered in other languages are searched too, whatever language the member reads in.
                    || b.Translations.Any(t => EF.Functions.ILike(t.Title!, pattern) || EF.Functions.ILike(t.Author!, pattern)
                        || EF.Functions.ILike(t.Description!, pattern)))
                .OrderByDescending(b => b.SearchVector!.Rank(EF.Functions.WebSearchToTsQuery("simple", search)))
                .ThenBy(shownTitle);
        }
        else
        {
            ordered = books.Where(b => b.Title.Contains(search) || (b.Author != null && b.Author.Contains(search))
                    || b.Translations.Any(t => (t.Title != null && t.Title.Contains(search)) || (t.Author != null && t.Author.Contains(search))))
                .OrderBy(shownTitle);
        }

        var rows = await ordered.Skip((page - 1) * PageSize).Take(PageSize + 1)
            .Select(b => new { b.Id, b.Title, b.Author, b.HasCover, b.Mode, b.RatingAverage, b.RatingCount, CanRead = readable.Any(r => r.Id == b.Id) })
            .ToListAsync(ct);

        // On "My subscriptions", say how long each book stays and which ones the member uploaded.
        var notes = new Dictionary<Guid, string>();
        if (mine && Lending.IsLimited(User))
        {
            var ids = rows.Select(r => r.Id).ToList();
            var now = clock.GetUtcNow();
            var ends = await AccessService.ActiveBookSubscriptions(db, userId, now).Where(x => ids.Contains(x.BookId!.Value))
                .Select(x => new { BookId = x.BookId!.Value, x.ExpiresAt }).ToListAsync(ct);
            foreach (var e in ends)
                if (e.ExpiresAt is { } until)
                    notes[e.BookId] = L["Until {0}", until.ToLocalTime().ToString("d MMM", System.Globalization.CultureInfo.CurrentCulture)].Value;
            var own = await db.Books.Where(b => ids.Contains(b.Id) && b.UploadedById == userId).Select(b => b.Id).ToListAsync(ct);
            foreach (var ownId in own) notes[ownId] = L["Uploaded by you"].Value;
        }

        // Book counts next to each category (its sub categories included) and next to "All books".
        var links = (await visible.SelectMany(b => b.Categories.Select(c => new { b.Id, c.CategoryId })).ToListAsync(ct))
            .Select(x => (x.Id, x.CategoryId)).ToList();
        var showOverview = current is null && string.IsNullOrEmpty(search) && !mine && !filtered && page == 1;

        return View(new LibraryVm
        {
            CategoryCounts = LibraryStats.CountPerCategory(tree, links),
            TotalBooks = await visible.CountAsync(ct),
            Overview = showOverview ? await LibraryStats.BuildAsync(db, visible, tree, links, s => L[s].Value, bookText, ct) : null,
            Roots = tree.Roots,
            Current = current,
            Breadcrumb = current is null ? [] : tree.Trail(current.Id),
            SubscribedIds = await access.SubscribedCategoryIdsAsync(userId, ct),
            SubscribedPaths = await access.SubscribedPathsAsync(userId, ct),
            Books = await bookText.LocalizeAsync(rows.Take(PageSize)
                .Select(r => new BookCard(r.Id, r.Title, r.Author, r.HasCover, r.Mode, r.CanRead, Rating: r.RatingCount > 0 ? r.RatingAverage : null,
                    Note: notes.GetValueOrDefault(r.Id))).ToList(), ct),
            Query = q,
            Authors = LibraryFacets.TopWith(authors, chosenAuthor),
            AuthorTotal = authors.Count,
            Publishers = LibraryFacets.TopWith(publishers, chosenPublisher),
            PublisherTotal = publishers.Count,
            Author = author,
            AuthorName = chosenAuthor?.Name ?? author,
            Publisher = publisher,
            PublisherName = chosenPublisher?.Name,
            FilteredTotal = filteredTotal,
            MySubscriptionsOnly = mine,
            Page = page,
            HasMore = rows.Count > PageSize,
            Limited = Lending.IsLimited(User),
            SlotsInUse = await lending.SlotsInUseAsync(db, userId, ct),
            MaxBooks = lending.MaxBooks,
        });
    }

    /// <summary>Authors for the library's side list: the top ones, or from <see cref="LibraryFacets.MinSearchLength"/> characters every author whose name contains <paramref name="q"/>.</summary>
    [HttpGet]
    public async Task<IActionResult> Authors(string? q, CancellationToken ct) =>
        FacetJson(LibraryFacets.Search(await LibraryFacets.AuthorsAsync(db, access.VisibleBooks(User), ct), q));

    /// <summary>Publishers for the library's side list, searched the same way as <see cref="Authors"/>.</summary>
    [HttpGet]
    public async Task<IActionResult> Publishers(string? q, CancellationToken ct) =>
        FacetJson(LibraryFacets.Search(await LibraryFacets.PublishersAsync(db, access.VisibleBooks(User), ct), q));

    private JsonResult FacetJson(List<FacetItem> items) =>
        Json(items.Select(i => new { key = i.Key, name = i.Name, count = i.Count }));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Subscribe(int id, string? returnUrl, CancellationToken ct)
    {
        var userId = AccessService.UserId(User);
        if (!await db.Categories.AnyAsync(c => c.Id == id, ct)) return NotFound();
        if (!await db.Subscriptions.AnyAsync(s => s.UserId == userId && s.CategoryId == id, ct))
        {
            db.Subscriptions.Add(new Subscription { UserId = userId, CategoryId = id });
            log.Add(ActivityTypes.Subscribed, userId, data: new { categoryId = id });
            await db.SaveChangesAsync(ct);
        }
        return LocalRedirectOrLibrary(returnUrl, id);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Unsubscribe(int id, string? returnUrl, CancellationToken ct)
    {
        var userId = AccessService.UserId(User);
        var removed = await db.Subscriptions.Where(s => s.UserId == userId && s.CategoryId == id).ExecuteDeleteAsync(ct);
        if (removed > 0) await log.WriteAsync(ActivityTypes.Unsubscribed, userId, data: new { categoryId = id }, ct: ct);
        return LocalRedirectOrLibrary(returnUrl, id);
    }

    private static string LikePattern(string text) =>
        "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private IActionResult LocalRedirectOrLibrary(string? returnUrl, int category) =>
        Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl) : RedirectToAction(nameof(Index), new { category });
}
