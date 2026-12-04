using Microsoft.EntityFrameworkCore;
using Obrl.Web.Data;
using Obrl.Web.Domain;

namespace Obrl.Web.Services.Email;

/// <summary>
/// Which emails OBRL sends, chosen by Admins under Admin &gt; Settings. All are on until an Admin turns them off,
/// and none goes out while the mail server is not set up (<see cref="ObrlOptions.Email"/>).
/// </summary>
public sealed class EmailSettings(TimeProvider clock)
{
    public const string NotifyUploadsKey = "EmailNotifyUploads";
    public const string WelcomeUsersKey = "EmailWelcomeUsers";
    public const string NewBooksKey = "EmailNewBooksDaily";
    public const string WeeklyKey = "EmailWeeklyDigest";
    public const string MonthlyKey = "EmailMonthlyDigest";
    public const string SendHourKey = "EmailSendHour";

    /// <summary>The hour (library time) scheduled emails go out at, unless an Admin picks another.</summary>
    public const int DefaultSendHour = 7;

    private volatile bool _notifyUploads = true;
    private volatile bool _welcomeUsers = true;
    private volatile bool _newBooks = true;
    private volatile bool _weekly = true;
    private volatile bool _monthly = true;
    private volatile int _sendHour = DefaultSendHour;

    /// <summary>Email Moderators and Admins when a book is uploaded.</summary>
    public bool NotifyUploads => _notifyUploads;

    /// <summary>Email new members (and members given a new temporary password) their sign-in details.</summary>
    public bool WelcomeUsers => _welcomeUsers;

    /// <summary>Send the daily new books email (to members who want it, on days with new books).</summary>
    public bool NewBooksDaily => _newBooks;

    /// <summary>Send the weekly digest (to members who want it).</summary>
    public bool WeeklyDigest => _weekly;

    /// <summary>Send the monthly digest (to members who want it).</summary>
    public bool MonthlyDigest => _monthly;

    /// <summary>Hour of the day (0-23, library time) the scheduled emails go out.</summary>
    public int SendHour => _sendHour;

    /// <summary>Whether the Admin has this scheduled email turned on for the library.</summary>
    public bool IsOn(string kind) => kind switch
    {
        EmailKinds.NewBooks => NewBooksDaily,
        EmailKinds.Weekly => WeeklyDigest,
        EmailKinds.Monthly => MonthlyDigest,
        _ => false,
    };

    public async Task LoadAsync(ObrlDbContext db)
    {
        string[] keys = [NotifyUploadsKey, WelcomeUsersKey, NewBooksKey, WeeklyKey, MonthlyKey, SendHourKey];
        var rows = await db.SiteSettings.AsNoTracking()
            .Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        bool On(string key) => !rows.TryGetValue(key, out var v) || v != "false";
        _notifyUploads = On(NotifyUploadsKey);
        _welcomeUsers = On(WelcomeUsersKey);
        _newBooks = On(NewBooksKey);
        _weekly = On(WeeklyKey);
        _monthly = On(MonthlyKey);
        _sendHour = rows.TryGetValue(SendHourKey, out var h) && int.TryParse(h, out var hour) && hour is >= 0 and <= 23 ? hour : DefaultSendHour;
    }

    /// <summary>Saves which scheduled emails go out, and when.</summary>
    public async Task SaveScheduleAsync(ObrlDbContext db, bool newBooks, bool weekly, bool monthly, int sendHour, string adminId)
    {
        sendHour = Math.Clamp(sendHour, 0, 23);
        await SetAsync(db, NewBooksKey, newBooks, adminId);
        await SetAsync(db, WeeklyKey, weekly, adminId);
        await SetAsync(db, MonthlyKey, monthly, adminId);
        await SetTextAsync(db, SendHourKey, sendHour.ToString(System.Globalization.CultureInfo.InvariantCulture), adminId);
        await db.SaveChangesAsync();
        _newBooks = newBooks;
        _weekly = weekly;
        _monthly = monthly;
        _sendHour = sendHour;
    }

    public async Task SaveAsync(ObrlDbContext db, bool notifyUploads, bool welcomeUsers, string adminId)
    {
        await SetAsync(db, NotifyUploadsKey, notifyUploads, adminId);
        await SetAsync(db, WelcomeUsersKey, welcomeUsers, adminId);
        await db.SaveChangesAsync();
        _notifyUploads = notifyUploads;
        _welcomeUsers = welcomeUsers;
    }

    private Task SetAsync(ObrlDbContext db, string key, bool value, string adminId) =>
        SetTextAsync(db, key, value ? "true" : "false", adminId);

    private async Task SetTextAsync(ObrlDbContext db, string key, string value, string adminId)
    {
        var row = await db.SiteSettings.FirstOrDefaultAsync(s => s.Key == key);
        if (row is null) db.SiteSettings.Add(row = new SiteSetting { Key = key });
        row.Value = value;
        row.UpdatedAt = clock.GetUtcNow();
        row.UpdatedById = adminId;
    }
}
