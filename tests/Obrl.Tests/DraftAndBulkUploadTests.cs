using Microsoft.EntityFrameworkCore;
using Obrl.Web.Controllers;
using Obrl.Web.Data;
using Obrl.Web.Domain;
using Obrl.Web.Services;

namespace Obrl.Tests;

/// <summary>Drafts (books Admins and Moderators upload) stay hidden from readers until published; bulk upload titles.</summary>
public class DraftAndBulkUploadTests : IDisposable
{
    private readonly ObrlDbContext _db;
    private readonly Book _published, _draft;
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    public DraftAndBulkUploadTests()
    {
        _db = new ObrlDbContext(new DbContextOptionsBuilder<ObrlDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _db.Categories.Add(new Category { Id = 1, Name = "Fiction", Path = "/1/" });
        _published = Book("Published");
        _draft = Book("Draft");
        _draft.IsPublished = false;
        _db.Books.AddRange(_published, _draft);
        _db.SaveChanges();
    }

    private static Book Book(string title) => new()
    {
        Title = title,
        Status = BookStatus.Ready,
        UploadedById = "admin",
        Categories = [new BookCategory { CategoryId = 1 }],
    };

    private List<string> Visible(string user, bool everything = false) =>
        AccessService.VisibleBooks(_db, user, everything).Select(b => b.Title).OrderBy(t => t).ToList();

    [Fact]
    public void Drafts_are_not_listed_for_readers() =>
        Assert.Equal(["Published"], Visible("reader"));

    [Fact]
    public void Moderators_and_admins_see_drafts() =>
        Assert.Equal(["Draft", "Published"], Visible("mod", everything: true));

    [Fact]
    public void Drafts_stay_locked_even_for_subscribers()
    {
        _db.Subscriptions.AddRange(
            new Subscription { UserId = "reader", BookId = _draft.Id },
            new Subscription { UserId = "reader", BookId = _published.Id });
        _db.SaveChanges();
        var readable = AccessService.ReadableBooks(_db, "reader", false, Now).Select(b => b.Title).ToList();
        Assert.Equal(["Published"], readable);
    }

    [Fact]
    public void Drafts_do_not_show_in_followed_categories()
    {
        _db.Subscriptions.Add(new Subscription { UserId = "reader", CategoryId = 1 });
        _db.SaveChanges();
        Assert.Equal(["Published"], AccessService.FollowedBooks(_db, "reader").Select(b => b.Title).ToList());
    }

    [Fact]
    public void Publishing_a_draft_lists_it()
    {
        _draft.IsPublished = true;
        _db.SaveChanges();
        Assert.Equal(["Draft", "Published"], Visible("reader"));
    }

    [Fact]
    public void Books_are_published_unless_marked_as_drafts() =>
        Assert.True(new Book().IsPublished && new Book().IsListed);

    [Theory]
    [InlineData("Mahabharatam Vol 1.pdf", "Mahabharatam Vol 1")]
    [InlineData("The_Great-Book.v2.epub", "The_Great-Book.v2")]
    [InlineData(@"C:\fakepath\notes.txt", "notes")]
    [InlineData("  spaced  .docx", "spaced")]
    [InlineData("README", "README")]
    [InlineData(".pdf", ".pdf")]
    public void Bulk_upload_titles_come_from_the_file_name(string fileName, string title) =>
        Assert.Equal(title, UploadsController.TitleFromFileName(fileName));

    [Fact]
    public void Long_file_names_are_cut_to_the_title_limit() =>
        Assert.Equal(300, UploadsController.TitleFromFileName(new string('a', 400) + ".pdf").Length);

    public void Dispose() => _db.Dispose();
}
