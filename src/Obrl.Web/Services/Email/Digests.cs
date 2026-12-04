using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Obrl.Web.Data;
using Obrl.Web.Domain;
using Obrl.Web.Localization;

namespace Obrl.Web.Services.Email;

/// <summary>
/// The time a scheduled email covers: from <see cref="Start"/> up to (not including) <see cref="End"/>, as days in the
/// library's time zone, and the same moments in UTC for the database.
/// </summary>
public sealed record DigestPeriod(string Kind, DateOnly Start, DateOnly End, DateTimeOffset StartUtc, DateTimeOffset EndUtc)
{
    /// <summary>The last day the period covers.</summary>
    public DateOnly LastDay => End.AddDays(-1);
}

/// <summary>
/// When the scheduled emails go out. Each covers the last whole day, week (Monday to Sunday) or month, and goes out at
/// the hour an Admin picked on the first day after it. When OBRL was not running at that time, it catches up later:
/// the same day for the new books email, within 2 days for the weekly digest and 3 days for the monthly one. Older
/// periods are skipped, so a long outage does not end in a pile of stale emails.
/// </summary>
public static class DigestSchedule
{
    public static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Local;
        }
    }

    /// <summary>The period whose email is due now, or null when none is.</summary>
    public static DigestPeriod? Due(string kind, DateTimeOffset nowUtc, TimeZoneInfo zone, int sendHour)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        var (start, end) = LastCompleted(kind, DateOnly.FromDateTime(local));
        var sendAt = end.ToDateTime(new TimeOnly(Math.Clamp(sendHour, 0, 23), 0));
        var graceDays = kind switch { EmailKinds.Weekly => 2, EmailKinds.Monthly => 3, _ => 1 };
        if (local < sendAt || local >= end.AddDays(graceDays).ToDateTime(TimeOnly.MinValue).AddHours(sendHour)) return null;
        return Period(kind, start, end, zone);
    }

    /// <summary>The last whole day, week or month before <paramref name="today"/>.</summary>
    public static (DateOnly Start, DateOnly End) LastCompleted(string kind, DateOnly today)
    {
        switch (kind)
        {
            case EmailKinds.Weekly:
                var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
                return (monday.AddDays(-7), monday);
            case EmailKinds.Monthly:
                var first = new DateOnly(today.Year, today.Month, 1);
                return (first.AddMonths(-1), first);
            default:
                return (today.AddDays(-1), today);
        }
    }

    /// <summary>The day, week or month up to now: what an Admin's preview shows.</summary>
    public static DigestPeriod UpToNow(string kind, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        var start = kind switch
        {
            EmailKinds.Weekly => today.AddDays(-6),
            EmailKinds.Monthly => today.AddMonths(-1).AddDays(1),
            _ => today,
        };
        var p = Period(kind, start, today.AddDays(1), zone);
        return p with { EndUtc = nowUtc };
    }

    public static DigestPeriod Period(string kind, DateOnly start, DateOnly end, TimeZoneInfo zone) =>
        new(kind, start, end, ToUtc(start, zone), ToUtc(end, zone));

    private static DateTimeOffset ToUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Midnight can fall in a daylight-saving gap in a few zones; the next valid hour is close enough.
        while (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }

    /// <summary>
    /// When a book reached readers: the latest of upload, ready, approval and publishing. A book unpublished and
    /// published again counts as new again.
    /// </summary>
    public static DateTimeOffset AddedAt(DateTimeOffset createdAt, DateTimeOffset? readyAt, DateTimeOffset? approvedAt, DateTimeOffset? publishedAt)
    {
        var at = createdAt;
        foreach (var t in new[] { readyAt, approvedAt, publishedAt })
            if (t is { } v && v > at) at = v;
        return at;
    }
}

/// <summary>
/// Signed links that stop one kind of scheduled email (or all of them) without signing in. The token holds the member
/// and the email kind, protected with the app's data protection keys, so it cannot be made up or changed.
/// </summary>
public sealed class UnsubscribeTokens(IDataProtectionProvider protection)
{
    public const string AllKinds = "all";
    private readonly IDataProtector _protector = protection.CreateProtector("Obrl.Email.Unsubscribe.v1");

    public string Create(string userId, string kind) => _protector.Protect($"{kind}\n{userId}");

    public (string UserId, string Kind)? Read(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var parts = _protector.Unprotect(token).Split('\n', 2);
            if (parts.Length != 2) return null;
            var kind = parts[0];
            return kind == AllKinds || EmailKinds.All.Contains(kind) ? (parts[1], kind) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Turns off the member's choice for <paramref name="kind"/> (all three scheduled emails for <see cref="AllKinds"/>).</summary>
    public static void Apply(ApplicationUser user, string kind)
    {
        if (kind is EmailKinds.NewBooks or AllKinds) user.EmailNewBooks = false;
        if (kind is EmailKinds.Weekly or AllKinds) user.EmailWeeklyDigest = false;
        if (kind is EmailKinds.Monthly or AllKinds) user.EmailMonthlyDigest = false;
    }
}

/// <summary>What a run did: emails sent, failed, and members skipped because they already had it.</summary>
public sealed record DigestRunResult(int Sent, int Failed, int Skipped, int Books);

/// <summary>Builds and sends the daily new books email and the weekly and monthly digests.</summary>
public sealed class DigestSender(
    ObrlDbContext db,
    Mailer mailer,
    EmailSettings settings,
    UnsubscribeTokens tokens,
    TimeProvider clock,
    IOptionsMonitor<ObrlOptions> options,
    IStringLocalizer<SharedResource> L,
    ILogger<DigestSender> logger)
{
    public const int MaxAttempts = 3;
    public const double CompletePercent = 99.5;
    private const int ListLimit = 30;
    private const int Top = 5;

    /// <summary>
    /// Sends the email for <paramref name="period"/> to every member who wants it and has not had it yet. The
    /// delivery row is saved before sending, so a member never gets the same email twice. Failed emails are tried
    /// again on a later run, at most an hour apart and <see cref="MaxAttempts"/> times in all.
    /// </summary>
    public async Task<DigestRunResult> RunAsync(DigestPeriod period, CancellationToken ct)
    {
        var kind = period.Kind;
        if (!mailer.IsConfigured || !settings.IsOn(kind)) return new(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(options.CurrentValue.PublicUrl))
        {
            logger.LogWarning("Scheduled emails need Obrl:PublicUrl (the address members open the library at) for their links; none sent.");
            return new(0, 0, 0, 0);
        }

        var data = await LoadLibraryAsync(period, ct);
        // The new books email only goes out on days with new books.
        if (kind == EmailKinds.NewBooks && data.NewBooks.Count == 0) return new(0, 0, 0, 0);

        var now = clock.GetUtcNow();
        var recipients = await Recipients(kind, now).ToListAsync(ct);
        var done = await db.EmailDeliveries.Where(d => d.Kind == kind && d.Period == period.Start).ToDictionaryAsync(d => d.UserId, ct);

        int sent = 0, failed = 0, skipped = 0;
        foreach (var user in recipients)
        {
            ct.ThrowIfCancellationRequested();
            if (done.TryGetValue(user.Id, out var row))
            {
                // Sent, still being sent (or OBRL stopped mid-send: not retried, to be safe), out of tries, or tried too recently.
                if (row.SentAt is not null || row.LastError is null || row.Attempts >= MaxAttempts || now - row.LastAttemptAt < TimeSpan.FromHours(1))
                {
                    skipped++;
                    continue;
                }
                row.Attempts++;
                row.LastAttemptAt = now;
                row.LastError = null;
            }
            else
            {
                row = new EmailDelivery { Kind = kind, Period = period.Start, UserId = user.Id, CreatedAt = now, LastAttemptAt = now, Attempts = 1 };
                db.EmailDeliveries.Add(row);
            }
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another run claimed this member first.
                db.ChangeTracker.Clear();
                skipped++;
                continue;
            }

            try
            {
                var mail = await BuildAsync(user, period, data, preview: false, ct);
                await mailer.SendAsync(mail, ct);
                row.SentAt = clock.GetUtcNow();
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "{Kind} email for {Period} to {Email} could not be sent.", kind, period.Start, user.Email);
                row.LastError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
                failed++;
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }

        if (sent + failed > 0)
        {
            db.ActivityEvents.Add(new ActivityEvent
            {
                Type = failed > 0 && sent == 0 ? ActivityTypes.EmailFailed : ActivityTypes.EmailSent,
                Data = System.Text.Json.JsonSerializer.Serialize(new { kind, period = period.Start.ToString("yyyy-MM-dd"), sent, failed, books = data.NewBooks.Count }),
            });
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("{Kind} email for {Period}: {Sent} sent, {Failed} failed.", kind, period.Start, sent, failed);
        }
        return new(sent, failed, skipped, data.NewBooks.Count);
    }

    /// <summary>Sends an Admin this kind of email for the day, week or month up to now. Returns null when sent, or the error.</summary>
    public async Task<string?> PreviewAsync(string kind, string userId, CancellationToken ct)
    {
        if (!mailer.IsConfigured) return L["Email is not set up on the server."].Value;
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user?.Email is null) return L["Your account has no email address."].Value;
        var period = DigestSchedule.UpToNow(kind, clock.GetUtcNow(), DigestSchedule.Zone(options.CurrentValue.TimeZone));
        try
        {
            var mail = await BuildAsync(user, period, await LoadLibraryAsync(period, ct), preview: true, ct);
            await mailer.SendAsync(mail, ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Preview of the {Kind} email failed.", kind);
            return ex.Message;
        }
    }

    /// <summary>Members who chose this email, with an address and not locked out.</summary>
    public IQueryable<ApplicationUser> Recipients(string kind, DateTimeOffset now)
    {
        var q = db.Users.Where(u => u.Email != null && u.Email != "" && (u.LockoutEnd == null || u.LockoutEnd < now));
        return kind switch
        {
            EmailKinds.NewBooks => q.Where(u => u.EmailNewBooks),
            EmailKinds.Weekly => q.Where(u => u.EmailWeeklyDigest),
            EmailKinds.Monthly => q.Where(u => u.EmailMonthlyDigest),
            _ => q.Where(u => false),
        };
    }

    // ---------- What the library looks like for the period ----------

    public sealed record BookRow(Guid Id, string Title, string? Author, int? LanguageId, List<string> CategoryPaths);

    public sealed class LibraryData
    {
        public List<BookRow> NewBooks { get; init; } = [];
        public List<(Guid Id, int Count)> MostRead { get; init; } = [];
        public List<(Guid Id, int Count)> MostSubscribed { get; init; } = [];
        public List<(Guid Id, double Average, int Count)> TopRated { get; init; } = [];
        public Dictionary<Guid, string> Titles { get; init; } = [];
        public Dictionary<(Guid, string), BookTranslation> Translations { get; init; } = [];
        public Dictionary<int, string> LanguageNames { get; init; } = [];
        public int Books { get; init; }
        public int Authors { get; init; }
        public int Publishers { get; init; }
        public int Categories { get; init; }
        public int Languages { get; init; }
        public int Members { get; init; }
        public int ActiveReaders { get; init; }
    }

    private IQueryable<Book> Listed => db.Books.Where(b => b.Status == BookStatus.Ready && b.IsApproved && b.IsPublished);

    public async Task<LibraryData> LoadLibraryAsync(DigestPeriod p, CancellationToken ct)
    {
        DateTimeOffset from = p.StartUtc, to = p.EndUtc;
        var candidates = await Listed.AsNoTracking()
            .Where(b => (b.CreatedAt >= from && b.CreatedAt < to) || (b.ReadyAt >= from && b.ReadyAt < to)
                     || (b.ApprovedAt >= from && b.ApprovedAt < to) || (b.PublishedAt >= from && b.PublishedAt < to))
            .Select(b => new
            {
                b.Id, b.Title, b.Author, b.LanguageId, b.CreatedAt, b.ReadyAt, b.ApprovedAt, b.PublishedAt,
                Paths = b.Categories.Select(c => c.Category!.Path).ToList(),
            })
            .ToListAsync(ct);
        var newBooks = candidates
            .Select(b => (Book: b, At: DigestSchedule.AddedAt(b.CreatedAt, b.ReadyAt, b.ApprovedAt, b.PublishedAt)))
            .Where(x => x.At >= from && x.At < to)
            .OrderByDescending(x => x.At)
            .Select(x => new BookRow(x.Book.Id, x.Book.Title, x.Book.Author, x.Book.LanguageId, x.Book.Paths))
            .ToList();

        if (p.Kind == EmailKinds.NewBooks)
        {
            return new LibraryData
            {
                NewBooks = newBooks,
                Translations = await TranslationsAsync(newBooks.Select(b => b.Id), ct),
                LanguageNames = await db.BookLanguages.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, ct),
            };
        }

        var listedIds = Listed.Select(b => b.Id);
        var mostRead = await db.ActivityEvents.AsNoTracking()
            .Where(e => e.Type == ActivityTypes.BookOpened && e.At >= from && e.At < to && e.BookId != null && listedIds.Contains(e.BookId!.Value))
            .GroupBy(e => e.BookId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Select(e => e.UserId).Distinct().Count() })
            .OrderByDescending(x => x.Count).Take(Top).ToListAsync(ct);
        var mostSubscribed = await db.ActivityEvents.AsNoTracking()
            .Where(e => e.Type == ActivityTypes.Subscribed && e.At >= from && e.At < to && e.BookId != null && listedIds.Contains(e.BookId!.Value))
            .GroupBy(e => e.BookId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Select(e => e.UserId).Distinct().Count() })
            .OrderByDescending(x => x.Count).Take(Top).ToListAsync(ct);
        var topRated = await Listed.AsNoTracking().Where(b => b.RatingCount > 0)
            .OrderByDescending(b => b.RatingAverage).ThenByDescending(b => b.RatingCount).Take(Top)
            .Select(b => new { b.Id, b.RatingAverage, b.RatingCount }).ToListAsync(ct);

        var ids = mostRead.Select(x => x.Id).Concat(mostSubscribed.Select(x => x.Id)).Concat(topRated.Select(x => x.Id)).Distinct().ToList();
        var authors = await Listed.Where(b => b.Author != null && b.Author != "").Select(b => b.Author!).ToListAsync(ct);

        return new LibraryData
        {
            NewBooks = newBooks,
            MostRead = mostRead.Select(x => (x.Id, x.Count)).ToList(),
            MostSubscribed = mostSubscribed.Select(x => (x.Id, x.Count)).ToList(),
            TopRated = topRated.Select(x => (x.Id, x.RatingAverage, x.RatingCount)).ToList(),
            Titles = await db.Books.AsNoTracking().Where(b => ids.Contains(b.Id)).ToDictionaryAsync(b => b.Id, b => b.Title, ct),
            Translations = await TranslationsAsync(newBooks.Select(b => b.Id).Concat(ids), ct),
            LanguageNames = await db.BookLanguages.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, ct),
            Books = await Listed.CountAsync(ct),
            Authors = CountAuthors(authors),
            Publishers = await Listed.Where(b => b.PublisherId != null).Select(b => b.PublisherId).Distinct().CountAsync(ct),
            Categories = await db.Categories.CountAsync(ct),
            Languages = await Listed.Where(b => b.LanguageId != null).Select(b => b.LanguageId).Distinct().CountAsync(ct),
            Members = await db.Users.CountAsync(ct),
            ActiveReaders = await db.ActivityEvents.Where(e => e.Type == ActivityTypes.BookOpened && e.At >= from && e.At < to && e.UserId != null)
                .Select(e => e.UserId).Distinct().CountAsync(ct),
        };
    }

    /// <summary>Distinct authors, ignoring case and extra spaces.</summary>
    public static int CountAuthors(IEnumerable<string> authors) =>
        authors.Select(a => string.Join(' ', a.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant())
            .Where(a => a.Length > 0).Distinct().Count();

    private async Task<Dictionary<(Guid, string), BookTranslation>> TranslationsAsync(IEnumerable<Guid> bookIds, CancellationToken ct)
    {
        var ids = bookIds.Distinct().ToList();
        if (ids.Count == 0) return [];
        return await db.BookTranslations.AsNoTracking().Where(t => ids.Contains(t.BookId))
            .ToDictionaryAsync(t => (t.BookId, t.Language), ct);
    }

    // ---------- The email ----------

    private sealed record ReadingRow(Guid BookId, string Title, double Percent, DateTimeOffset UpdatedAt);

    public async Task<OutgoingMail> BuildAsync(ApplicationUser user, DigestPeriod p, LibraryData data, bool preview, CancellationToken ct)
    {
        // Personal figures (not needed for the new books email).
        var now = clock.GetUtcNow();
        List<(Guid BookId, string Title, DateTimeOffset? ExpiresAt)> subscriptions = [];
        List<ReadingRow> reading = [], finished = [];
        var opened = 0;
        List<string> followedPaths = [];
        if (p.Kind != EmailKinds.NewBooks)
        {
            subscriptions = (await AccessService.ActiveBookSubscriptions(db, user.Id, now).AsNoTracking()
                    .OrderBy(s => s.ExpiresAt == null).ThenBy(s => s.ExpiresAt)
                    .Select(s => new { BookId = s.BookId!.Value, s.Book!.Title, s.ExpiresAt }).ToListAsync(ct))
                .Select(s => (s.BookId, s.Title, s.ExpiresAt)).ToList();
            var progress = await db.ReadingProgress.AsNoTracking()
                .Where(r => r.UserId == user.Id && r.Book!.Status == BookStatus.Ready)
                .OrderByDescending(r => r.UpdatedAt).Take(50)
                .Select(r => new ReadingRow(r.BookId, r.Book!.Title, r.PercentComplete, r.UpdatedAt)).ToListAsync(ct);
            reading = progress.Where(r => r.Percent < CompletePercent).Take(Top).ToList();
            finished = progress.Where(r => r.Percent >= CompletePercent && r.UpdatedAt >= p.StartUtc && r.UpdatedAt < p.EndUtc).ToList();
            opened = await db.ActivityEvents.Where(e => e.UserId == user.Id && e.Type == ActivityTypes.BookOpened && e.At >= p.StartUtc && e.At < p.EndUtc)
                .Select(e => e.BookId).Distinct().CountAsync(ct);
            followedPaths = await db.Subscriptions.Where(s => s.UserId == user.Id && s.CategoryId != null).Select(s => s.Category!.Path).ToListAsync(ct);
        }
        var personalIds = subscriptions.Select(s => s.BookId).Concat(reading.Select(r => r.BookId)).Concat(finished.Select(r => r.BookId)).ToList();
        var personalTranslations = await TranslationsAsync(personalIds, ct);

        using var _ = Notifications.UseLanguage(user.Language, Languages.Default);
        var lang = BookText.CurrentLanguage;
        var culture = CultureInfo.CurrentCulture;
        string Title(Guid id, string english)
        {
            if (lang is null) return english;
            var t = data.Translations.GetValueOrDefault((id, lang)) ?? personalTranslations.GetValueOrDefault((id, lang));
            return string.IsNullOrWhiteSpace(t?.Title) ? english : t.Title!;
        }
        string? Author(BookRow b)
        {
            var t = lang is null ? null : data.Translations.GetValueOrDefault((b.Id, lang));
            return string.IsNullOrWhiteSpace(t?.Author) ? b.Author : t.Author;
        }
        string Day(DateOnly d) => d.ToString("d MMMM yyyy", culture);
        string BookUrl(Guid id) => Link($"/books/{id}");
        MailItem NewBookItem(BookRow b)
        {
            var notes = new List<string>();
            if (Author(b) is { Length: > 0 } a) notes.Add(a);
            if (b.LanguageId is int l && data.LanguageNames.TryGetValue(l, out var name)) notes.Add(L[name].Value);
            return new MailItem(Title(b.Id, b.Title), BookUrl(b.Id), notes.Count > 0 ? string.Join(" · ", notes) : null);
        }

        var body = new MailBody();
        if (preview) body.Paragraph(L["Preview: this is the email as it would look now. It was sent to you only."].Value);
        body.Paragraph(L["Hello {0},", string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email! : user.DisplayName].Value);

        string subject;
        string why;
        if (p.Kind == EmailKinds.NewBooks)
        {
            var count = data.NewBooks.Count;
            subject = count == 1
                ? L["New in the library: {0}", Title(data.NewBooks[0].Id, data.NewBooks[0].Title)].Value
                : L["{0} new books in the library", count].Value;
            why = L["You get this email because you asked for an email on days when books are added to the library."].Value;
            if (count == 0)
            {
                body.Paragraph(L["No books were added in this period, so this email would not be sent."].Value);
            }
            else
            {
                body.Paragraph(p.Start == p.LastDay
                    ? L["These books were added to the library on {0}:", Day(p.Start)].Value
                    : L["These books were added to the library from {0} to {1}:", Day(p.Start), Day(p.LastDay)].Value);
                body.Items(data.NewBooks.Take(ListLimit).Select(NewBookItem));
                if (count > ListLimit) body.Paragraph(L["And {0} more.", count - ListLimit].Value);
            }
            body.Button(L["Open the library"].Value, Link("/Library"));
        }
        else
        {
            var weekly = p.Kind == EmailKinds.Weekly;
            var periodText = weekly ? $"{Day(p.Start)} – {Day(p.LastDay)}" : p.Start.ToString("MMMM yyyy", culture);
            subject = weekly ? L["Your weekly library digest: {0}", periodText].Value : L["Your monthly library digest: {0}", periodText].Value;
            why = weekly
                ? L["You get this email because you chose the weekly digest."].Value
                : L["You get this email because you chose the monthly digest."].Value;
            body.Paragraph(L["Here is what happened in the library from {0} to {1}.", Day(p.Start), Day(p.LastDay)].Value);

            // New books
            body.Heading(L["New books"].Value);
            if (data.NewBooks.Count == 0)
            {
                body.Paragraph(L["No new books in this period."].Value);
            }
            else
            {
                body.Paragraph(data.NewBooks.Count == 1 ? L["1 new book."].Value : L["{0} new books.", data.NewBooks.Count].Value);
                var followed = data.NewBooks.Where(b => b.CategoryPaths.Any(cp => followedPaths.Any(fp => cp.StartsWith(fp, StringComparison.Ordinal)))).ToList();
                if (followed.Count > 0)
                {
                    body.Paragraph(L["In the categories you follow:"].Value);
                    body.Items(followed.Take(ListLimit).Select(NewBookItem));
                    var others = data.NewBooks.Except(followed).ToList();
                    if (others.Count > 0)
                    {
                        body.Paragraph(L["Other new books:"].Value);
                        body.Items(others.Take(10).Select(NewBookItem));
                        if (others.Count > 10) body.Paragraph(L["And {0} more.", others.Count - 10].Value);
                    }
                }
                else
                {
                    body.Items(data.NewBooks.Take(10).Select(NewBookItem));
                    if (data.NewBooks.Count > 10) body.Paragraph(L["And {0} more.", data.NewBooks.Count - 10].Value);
                }
            }

            // The member's own reading
            body.Heading(L["Your reading"].Value);
            body.Figures(
            [
                (L["Subscribed books"].Value, subscriptions.Count.ToString(culture)),
                (L["Reading now"].Value, reading.Count.ToString(culture)),
                (L["Finished"].Value, finished.Count.ToString(culture)),
                (L["Books opened"].Value, opened.ToString(culture)),
            ]);
            if (reading.Count > 0)
            {
                body.Paragraph(L["Continue reading:"].Value);
                body.Items(reading.Select(r => new MailItem(Title(r.BookId, r.Title), Link($"/read/{r.BookId}"),
                    L["{0}% read", Math.Floor(r.Percent).ToString(culture)].Value)));
            }
            if (finished.Count > 0)
            {
                body.Paragraph(L["Finished in this period:"].Value);
                body.Items(finished.Select(r => new MailItem(Title(r.BookId, r.Title), BookUrl(r.BookId))));
            }
            if (subscriptions.Count > 0)
            {
                body.Paragraph(L["Your subscriptions:"].Value);
                body.Items(subscriptions.Select(s => new MailItem(Title(s.BookId, s.Title), BookUrl(s.BookId),
                    s.ExpiresAt is { } e ? L["until {0}", Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e, DigestSchedule.Zone(options.CurrentValue.TimeZone)).DateTime))].Value : null)));
            }
            else
            {
                body.Paragraph(L["You have no subscribed books at the moment. Find one in the library and subscribe to read it."].Value);
            }

            // What others read
            if (data.MostRead.Count > 0)
            {
                body.Heading(L["Most read"].Value);
                body.Items(data.MostRead.Select(x => new MailItem(Title(x.Id, data.Titles.GetValueOrDefault(x.Id, "")), BookUrl(x.Id),
                    x.Count == 1 ? L["1 reader"].Value : L["{0} readers", x.Count].Value)));
            }
            if (data.MostSubscribed.Count > 0)
            {
                body.Heading(L["Most subscribed"].Value);
                body.Items(data.MostSubscribed.Select(x => new MailItem(Title(x.Id, data.Titles.GetValueOrDefault(x.Id, "")), BookUrl(x.Id),
                    x.Count == 1 ? L["1 new subscription"].Value : L["{0} new subscriptions", x.Count].Value)));
            }
            if (data.TopRated.Count > 0)
            {
                body.Heading(L["Top rated"].Value);
                body.Items(data.TopRated.Select(x => new MailItem(Title(x.Id, data.Titles.GetValueOrDefault(x.Id, "")), BookUrl(x.Id),
                    "★ " + x.Average.ToString("0.0", culture) + " · " + (x.Count == 1 ? L["1 rating"].Value : L["{0} ratings", x.Count].Value))));
            }

            // The library in numbers
            body.Heading(L["The library in numbers"].Value);
            body.Figures(
            [
                (L["Books"].Value, data.Books.ToString("N0", culture)),
                (L["Authors"].Value, data.Authors.ToString("N0", culture)),
                (L["Publishers"].Value, data.Publishers.ToString("N0", culture)),
                (L["Categories"].Value, data.Categories.ToString("N0", culture)),
                (L["Languages"].Value, data.Languages.ToString("N0", culture)),
            ]);
            body.Figures(
            [
                (L["Members"].Value, data.Members.ToString("N0", culture)),
                (L["Read in this period"].Value, data.ActiveReaders.ToString("N0", culture)),
            ]);
            body.Button(L["Open the library"].Value, Link("/"));
        }

        var unsubscribe = Link("/notifications/unsubscribe?token=" + Uri.EscapeDataString(tokens.Create(user.Id, p.Kind)));
        body.Footer(why, L["Choose your emails"].Value, Link(Notifications.NotificationsPath), L["Unsubscribe from this email"].Value, unsubscribe);
        return body.ToMail(user.Email!, user.DisplayName, subject, unsubscribe);
    }

    private string Link(string path) => (options.CurrentValue.PublicUrl ?? "").TrimEnd('/') + path;
}

/// <summary>
/// Checks every few minutes whether a scheduled email is due (see <see cref="DigestSchedule"/>) and sends it.
/// Nothing is sent while the mail server is not set up.
/// </summary>
public sealed class DigestWorker(
    IServiceScopeFactory scopes,
    Mailer mailer,
    EmailSettings settings,
    TimeProvider clock,
    IOptionsMonitor<ObrlOptions> options,
    ILogger<DigestWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>Periods already dealt with since start-up, so later checks skip them without asking the database.</summary>
    private readonly HashSet<(string Kind, DateOnly Start)> _finished = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let start-up (migrations, settings) finish first.
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            await TickAsync(stoppingToken);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        if (!mailer.IsConfigured) return;
        var zone = DigestSchedule.Zone(options.CurrentValue.TimeZone);
        foreach (var kind in EmailKinds.All)
        {
            if (!settings.IsOn(kind)) continue;
            var period = DigestSchedule.Due(kind, clock.GetUtcNow(), zone, settings.SendHour);
            if (period is null || _finished.Contains((kind, period.Start))) continue;
            try
            {
                using var scope = scopes.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<DigestSender>().RunAsync(period, ct);
                // Failed emails are tried again on a later check; otherwise this period is done.
                if (result.Failed == 0) _finished.Add((kind, period.Start));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The {Kind} email run for {Period} failed.", kind, period.Start);
            }
        }
    }
}
