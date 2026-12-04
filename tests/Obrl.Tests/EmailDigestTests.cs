using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Obrl.Web;
using Obrl.Web.Data;
using Obrl.Web.Domain;
using Obrl.Web.Services;
using Obrl.Web.Services.Email;

namespace Obrl.Tests;

public class DigestScheduleTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static DateTimeOffset At(int y, int m, int d, int h, int min = 0) => new(y, m, d, h, min, 0, TimeSpan.Zero);

    [Fact]
    public void New_books_email_covers_yesterday_from_the_send_hour_until_midnight()
    {
        Assert.Null(DigestSchedule.Due(EmailKinds.NewBooks, At(2026, 12, 4, 6, 59), Utc, 7));
        var p = DigestSchedule.Due(EmailKinds.NewBooks, At(2026, 12, 4, 7, 0), Utc, 7)!;
        Assert.Equal(new DateOnly(2026, 12, 3), p.Start);
        Assert.Equal(new DateOnly(2026, 12, 4), p.End);
        Assert.Equal(new DateOnly(2026, 12, 3), p.LastDay);
        Assert.Equal(new DateOnly(2026, 12, 3), DigestSchedule.Due(EmailKinds.NewBooks, At(2026, 12, 4, 23, 59), Utc, 7)!.Start);
        // Just after midnight the next day's email is not due yet, and the day before is over.
        Assert.Null(DigestSchedule.Due(EmailKinds.NewBooks, At(2026, 12, 5, 0, 30), Utc, 7));
    }

    [Fact]
    public void Weekly_digest_goes_out_on_Monday_for_the_week_before_and_catches_up_for_two_days()
    {
        // 7 December 2026 is a Monday.
        Assert.Null(DigestSchedule.Due(EmailKinds.Weekly, At(2026, 12, 7, 6, 0), Utc, 7));
        var p = DigestSchedule.Due(EmailKinds.Weekly, At(2026, 12, 7, 7, 5), Utc, 7)!;
        Assert.Equal(new DateOnly(2026, 11, 30), p.Start);
        Assert.Equal(new DateOnly(2026, 12, 6), p.LastDay);
        Assert.Equal(p.Start, DigestSchedule.Due(EmailKinds.Weekly, At(2026, 12, 9, 6, 0), Utc, 7)!.Start);
        Assert.Null(DigestSchedule.Due(EmailKinds.Weekly, At(2026, 12, 9, 7, 0), Utc, 7));
        Assert.Null(DigestSchedule.Due(EmailKinds.Weekly, At(2026, 12, 11, 12, 0), Utc, 7));
    }

    [Fact]
    public void Monthly_digest_goes_out_on_the_first_for_the_month_before()
    {
        var p = DigestSchedule.Due(EmailKinds.Monthly, At(2027, 1, 1, 9, 0), Utc, 7)!;
        Assert.Equal(new DateOnly(2026, 12, 1), p.Start);
        Assert.Equal(new DateOnly(2027, 1, 1), p.End);
        Assert.NotNull(DigestSchedule.Due(EmailKinds.Monthly, At(2027, 1, 4, 6, 0), Utc, 7));
        Assert.Null(DigestSchedule.Due(EmailKinds.Monthly, At(2027, 1, 4, 7, 0), Utc, 7));
        Assert.Null(DigestSchedule.Due(EmailKinds.Monthly, At(2026, 12, 15, 7, 0), Utc, 7));
    }

    [Fact]
    public void Periods_follow_the_library_time_zone()
    {
        var india = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        // 01:45 UTC on 4 December is 07:15 in India: yesterday there is 3 December.
        var p = DigestSchedule.Due(EmailKinds.NewBooks, At(2026, 12, 4, 1, 45), india, 7)!;
        Assert.Equal(new DateOnly(2026, 12, 3), p.Start);
        Assert.Equal(At(2026, 12, 2, 18, 30), p.StartUtc);
        Assert.Equal(At(2026, 12, 3, 18, 30), p.EndUtc);
        Assert.Equal(TimeZoneInfo.Local, DigestSchedule.Zone(""));
        Assert.Equal(TimeZoneInfo.Local, DigestSchedule.Zone("Not/AZone"));
    }

    [Fact]
    public void A_book_counts_as_added_when_readers_can_first_see_it()
    {
        var created = At(2026, 12, 1, 10);
        Assert.Equal(created, DigestSchedule.AddedAt(created, null, null, null));
        Assert.Equal(At(2026, 12, 3, 9), DigestSchedule.AddedAt(created, At(2026, 12, 1, 10, 5), At(2026, 12, 2, 8), At(2026, 12, 3, 9)));
        Assert.Equal(At(2026, 12, 2, 8), DigestSchedule.AddedAt(created, At(2026, 12, 1, 11), At(2026, 12, 2, 8), created));
    }

    [Fact]
    public void Authors_are_counted_once_ignoring_case_and_spaces() =>
        Assert.Equal(2, DigestSender.CountAuthors(["Sri Sri", "sri  sri", " SRI SRI ", "Gurajada", ""]));
}

public class UnsubscribeTests
{
    private static readonly UnsubscribeTokens Tokens = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void Unsubscribe_links_round_trip_and_cannot_be_changed()
    {
        var token = Tokens.Create("user-1", EmailKinds.Weekly);
        Assert.Equal(("user-1", EmailKinds.Weekly), Tokens.Read(token));
        Assert.Null(Tokens.Read(token[..^2] + (token[^2] == 'A' ? "B" : "A") + token[^1]));
        Assert.Null(Tokens.Read("not-a-token"));
        Assert.Null(Tokens.Read(null));
    }

    [Fact]
    public void Unsubscribing_turns_off_only_that_email()
    {
        var user = new ApplicationUser { EmailNewBooks = true, EmailWeeklyDigest = true, EmailMonthlyDigest = true, EmailUploadNotices = true };
        UnsubscribeTokens.Apply(user, EmailKinds.Weekly);
        Assert.True(user.EmailNewBooks);
        Assert.False(user.EmailWeeklyDigest);
        Assert.True(user.EmailMonthlyDigest);
        UnsubscribeTokens.Apply(user, UnsubscribeTokens.AllKinds);
        Assert.False(user.EmailNewBooks);
        Assert.False(user.EmailMonthlyDigest);
        Assert.True(user.EmailUploadNotices);
    }

    [Fact]
    public void New_members_get_new_books_and_the_weekly_digest()
    {
        var user = new ApplicationUser();
        Assert.True(user.EmailNewBooks);
        Assert.True(user.EmailWeeklyDigest);
        Assert.False(user.EmailMonthlyDigest);
        Assert.True(user.EmailUploadNotices);
    }
}

public class DigestSenderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 7, 10, 0, TimeSpan.Zero); // a Monday

    private sealed class CapturingMailer(bool failFirst = false) : Mailer(new Monitor<ObrlOptions>(new()), NullLogger<Mailer>.Instance)
    {
        public List<OutgoingMail> Sent { get; } = [];
        private bool _failNext = failFirst;
        public override bool IsConfigured => true;

        public override Task SendAsync(OutgoingMail mail, CancellationToken ct = default)
        {
            if (_failNext)
            {
                _failNext = false;
                throw new InvalidOperationException("Mail server busy");
            }
            Sent.Add(mail);
            return Task.CompletedTask;
        }
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static IStringLocalizer<SharedResource> Localizer() =>
        new StringLocalizer<SharedResource>(new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance));

    private static (ObrlDbContext Db, DigestSender Sender, CapturingMailer Mailer, FakeTimeProvider Clock) Setup(
        DbContextOptions<ObrlDbContext> options, bool failFirst = false, FakeTimeProvider? clock = null)
    {
        clock ??= new FakeTimeProvider(Now);
        var db = new ObrlDbContext(options);
        var mailer = new CapturingMailer(failFirst);
        var sender = new DigestSender(db, mailer, new EmailSettings(clock), new UnsubscribeTokens(new EphemeralDataProtectionProvider()), clock,
            new Monitor<ObrlOptions>(new ObrlOptions { PublicUrl = "https://books.example.org", TimeZone = "UTC" }),
            Localizer(), NullLogger<DigestSender>.Instance);
        return (db, sender, mailer, clock);
    }

    private static DbContextOptions<ObrlDbContext> NewDb() =>
        new DbContextOptionsBuilder<ObrlDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static async Task SeedAsync(DbContextOptions<ObrlDbContext> options, bool withBook = true)
    {
        using var db = new ObrlDbContext(options);
        db.Users.AddRange(
            new ApplicationUser { Id = "ravi", Email = "ravi@example.org", UserName = "ravi@example.org", DisplayName = "Ravi" },
            new ApplicationUser { Id = "sita", Email = "sita@example.org", UserName = "sita@example.org", DisplayName = "Sita", EmailNewBooks = false, Language = "te" },
            new ApplicationUser
            {
                Id = "gone", Email = "gone@example.org", UserName = "gone@example.org", DisplayName = "Locked",
                LockoutEnd = Now.AddYears(1),
            });
        var sunday = new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero);
        if (withBook)
        {
            db.Books.Add(new Book
            {
                Title = "Kanyasulkam", Author = "Gurajada", Status = BookStatus.Ready, UploadedById = "ravi",
                CreatedAt = sunday, ReadyAt = sunday.AddMinutes(2), ApprovedAt = sunday,
            });
        }
        // Old books are not new, and a draft is not in the library yet.
        db.Books.Add(new Book { Title = "Old book", Status = BookStatus.Ready, UploadedById = "ravi", CreatedAt = sunday.AddDays(-30), ReadyAt = sunday.AddDays(-30) });
        db.Books.Add(new Book { Title = "Draft", Status = BookStatus.Ready, UploadedById = "ravi", CreatedAt = sunday, ReadyAt = sunday, IsPublished = false });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task New_books_email_goes_to_members_who_want_it_once_only()
    {
        var options = NewDb();
        await SeedAsync(options);
        var period = DigestSchedule.Due(EmailKinds.NewBooks, Now, TimeZoneInfo.Utc, 7)!;

        var (db, sender, mailer, _) = Setup(options);
        var first = await sender.RunAsync(period, default);
        Assert.Equal(1, first.Sent);
        Assert.Equal(1, first.Books);
        var mail = Assert.Single(mailer.Sent);
        Assert.Equal("ravi@example.org", mail.To);
        Assert.Contains("Kanyasulkam", mail.Text);
        Assert.Contains("Gurajada", mail.Text);
        Assert.DoesNotContain("Old book", mail.Text);
        Assert.DoesNotContain("Draft", mail.Text);
        Assert.StartsWith("https://books.example.org/notifications/unsubscribe?token=", mail.UnsubscribeUrl);

        var again = await sender.RunAsync(period, default);
        Assert.Equal(0, again.Sent);
        Assert.Single(mailer.Sent);
        Assert.NotNull((await db.EmailDeliveries.SingleAsync()).SentAt);
    }

    [Fact]
    public async Task No_new_books_no_email()
    {
        var options = NewDb();
        await SeedAsync(options, withBook: false);
        var (db, sender, mailer, _) = Setup(options);
        var result = await sender.RunAsync(DigestSchedule.Due(EmailKinds.NewBooks, Now, TimeZoneInfo.Utc, 7)!, default);
        Assert.Equal(0, result.Sent);
        Assert.Empty(mailer.Sent);
        Assert.Empty(db.EmailDeliveries);
    }

    [Fact]
    public async Task A_failed_email_is_tried_again_after_an_hour()
    {
        var options = NewDb();
        await SeedAsync(options);
        var period = DigestSchedule.Due(EmailKinds.NewBooks, Now, TimeZoneInfo.Utc, 7)!;
        var (_, sender, mailer, clock) = Setup(options, failFirst: true);

        Assert.Equal(1, (await sender.RunAsync(period, default)).Failed);
        Assert.Equal(0, (await sender.RunAsync(period, default)).Sent);
        clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(1, (await sender.RunAsync(period, default)).Sent);
        Assert.Single(mailer.Sent);
    }

    [Fact]
    public async Task Weekly_digest_has_new_books_reading_and_library_figures_in_the_members_language()
    {
        var options = NewDb();
        await SeedAsync(options);
        using (var db = new ObrlDbContext(options))
        {
            var book = await db.Books.SingleAsync(b => b.Title == "Kanyasulkam");
            db.BookTranslations.Add(new BookTranslation { BookId = book.Id, Language = "te", Title = "కన్యాశుల్కం" });
            db.Subscriptions.Add(new Subscription { UserId = "sita", BookId = book.Id, ExpiresAt = Now.AddDays(20) });
            db.ReadingProgress.Add(new ReadingProgress { UserId = "sita", BookId = book.Id, PercentComplete = 42, UpdatedAt = Now.AddDays(-1) });
            await db.SaveChangesAsync();
        }
        var (_, sender, mailer, _) = Setup(options);
        var result = await sender.RunAsync(DigestSchedule.Due(EmailKinds.Weekly, Now, TimeZoneInfo.Utc, 7)!, default);

        Assert.Equal(2, result.Sent);
        var sita = mailer.Sent.Single(m => m.To == "sita@example.org");
        Assert.Contains("కన్యాశుల్కం", sita.Text);
        Assert.Contains("42", sita.Text);
        Assert.Contains("https://books.example.org/read/", sita.Text);
        Assert.Contains("<h2", sita.Html);
        var ravi = mailer.Sent.Single(m => m.To == "ravi@example.org");
        Assert.Contains("Kanyasulkam", ravi.Text);
        Assert.Contains("Books: 2", ravi.Text); // Kanyasulkam and Old book; the draft is not counted
        Assert.Contains("Authors: 1", ravi.Text);
    }

    [Fact]
    public async Task Admins_can_turn_a_scheduled_email_off_for_everyone()
    {
        var options = NewDb();
        await SeedAsync(options);
        var (db, sender, mailer, clock) = Setup(options);
        var settings = new EmailSettings(clock);
        await settings.SaveScheduleAsync(db, newBooks: false, weekly: true, monthly: true, sendHour: 30, adminId: "admin");
        Assert.Equal(23, settings.SendHour);
        Assert.False(settings.IsOn(EmailKinds.NewBooks));

        var reloaded = new EmailSettings(clock);
        await reloaded.LoadAsync(db);
        Assert.False(reloaded.NewBooksDaily);
        Assert.True(reloaded.WeeklyDigest);
        Assert.Equal(23, reloaded.SendHour);

        var off = new DigestSender(db, mailer, reloaded, new UnsubscribeTokens(new EphemeralDataProtectionProvider()), clock,
            new Monitor<ObrlOptions>(new ObrlOptions { PublicUrl = "https://books.example.org" }), Localizer(), NullLogger<DigestSender>.Instance);
        Assert.Equal(0, (await off.RunAsync(DigestSchedule.Due(EmailKinds.NewBooks, Now, TimeZoneInfo.Utc, 7)!, default)).Sent);
        Assert.Empty(mailer.Sent);
    }
}
