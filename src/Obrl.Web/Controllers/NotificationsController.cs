using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Obrl.Web.Domain;
using Obrl.Web.Models;
using Obrl.Web.Services;
using Obrl.Web.Services.Email;

namespace Obrl.Web.Controllers;

/// <summary>
/// Each member picks the emails they want: new books, the weekly and monthly digests and (Moderators and Admins) upload
/// notices. Links in the scheduled emails stop one kind without signing in.
/// </summary>
[Route("notifications")]
public class NotificationsController(
    UserManager<ApplicationUser> users,
    UnsubscribeTokens tokens,
    Mailer mailer,
    EmailSettings settings,
    ActivityLog log,
    IStringLocalizer<SharedResource> L) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        return View(ToVm(user));
    }

    [HttpPost(""), ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(NotificationPrefsInput input)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        user.EmailNewBooks = input.NewBooks;
        user.EmailWeeklyDigest = input.Weekly;
        user.EmailMonthlyDigest = input.Monthly;
        if (AccessService.ReadsEverything(User)) user.EmailUploadNotices = input.UploadNotices;
        await users.UpdateAsync(user);
        await log.WriteAsync(ActivityTypes.SettingChanged, user.Id, data: new
        {
            setting = "EmailNotifications", input.NewBooks, input.Weekly, input.Monthly, uploads = user.EmailUploadNotices,
        });
        TempData["Message"] = L["Your email choices are saved."].Value;
        return RedirectToAction(nameof(Index));
    }

    /// <summary>The page an unsubscribe link opens: says which email it stops and asks to confirm, so link checkers in mail apps don't unsubscribe anyone.</summary>
    [AllowAnonymous, HttpGet("unsubscribe")]
    public async Task<IActionResult> Unsubscribe(string? token)
    {
        var target = tokens.Read(token);
        var user = target is null ? null : await users.FindByIdAsync(target.Value.UserId);
        return View(new UnsubscribeVm(user is null ? null : token, target?.Kind, user?.Email, Done: false));
    }

    /// <summary>
    /// Stops the email. Also the target of the mail app's one-click unsubscribe button (RFC 8058), which posts without
    /// a form token; the signed token in the link is what proves the request.
    /// </summary>
    [AllowAnonymous, IgnoreAntiforgeryToken, HttpPost("unsubscribe")]
    public async Task<IActionResult> UnsubscribeConfirmed([FromQuery] string? token, [FromForm(Name = "token")] string? formToken)
    {
        var value = string.IsNullOrWhiteSpace(token) ? formToken : token;
        var target = tokens.Read(value);
        var user = target is null ? null : await users.FindByIdAsync(target.Value.UserId);
        if (user is null || target is null) return View("Unsubscribe", new UnsubscribeVm(null, null, null, Done: false));
        UnsubscribeTokens.Apply(user, target.Value.Kind);
        await users.UpdateAsync(user);
        await log.WriteAsync(ActivityTypes.SettingChanged, user.Id, data: new { setting = "EmailUnsubscribe", kind = target.Value.Kind });
        return View("Unsubscribe", new UnsubscribeVm(null, target.Value.Kind, user.Email, Done: true));
    }

    private NotificationPrefsVm ToVm(ApplicationUser user) => new(
        user.EmailNewBooks, user.EmailWeeklyDigest, user.EmailMonthlyDigest, user.EmailUploadNotices,
        ShowUploadNotices: AccessService.ReadsEverything(User),
        EmailConfigured: mailer.IsConfigured,
        NewBooksOn: settings.NewBooksDaily, WeeklyOn: settings.WeeklyDigest, MonthlyOn: settings.MonthlyDigest, UploadsOn: settings.NotifyUploads,
        SendHour: settings.SendHour, Email: user.Email);
}
