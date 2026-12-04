using Microsoft.AspNetCore.Authentication.Cookies;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Obrl.Web.Data;
using Obrl.Web.Domain;
using Obrl.Web.Localization;
using Obrl.Web.Security;
using Obrl.Web.Services;
using Obrl.Web.Services.Ingest;
using Obrl.Web.Services.Rendering;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---------- Options and core services ----------
builder.Services.Configure<ObrlOptions>(config.GetSection(ObrlOptions.Section));
var obrl = config.GetSection(ObrlOptions.Section).Get<ObrlOptions>() ?? new ObrlOptions();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new FileEncryptor(
    FileEncryptor.LoadOrCreateKey(obrl.KeyFile, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Keys"))));
builder.Services.AddSingleton<BookStorage>();
builder.Services.AddSingleton<UrlSigner>();
builder.Services.AddSingleton<ExternalTools>();
builder.Services.AddSingleton<PageRenderer>();
builder.Services.AddSingleton<CoverService>();
builder.Services.AddScoped<BookProcessor>();
builder.Services.AddScoped<AccessService>();
builder.Services.AddSingleton<Lending>();
builder.Services.AddScoped<BookText>();
builder.Services.AddScoped<ActivityLog>();
builder.Services.AddHostedService<ConversionWorker>();
// Email (SMTP via MailKit). Off until Obrl:Email:Host and Obrl:Email:FromAddress are set.
builder.Services.AddSingleton<Obrl.Web.Services.Email.Mailer>();
builder.Services.AddSingleton<Obrl.Web.Services.Email.MailQueue>();
builder.Services.AddSingleton<Obrl.Web.Services.Email.EmailSettings>();
builder.Services.AddScoped<Obrl.Web.Services.Email.Notifications>();
builder.Services.AddHostedService<Obrl.Web.Services.Email.MailWorker>();
// Daily new books email and weekly / monthly digests, sent at the hour an Admin picks (Admin > Settings).
builder.Services.AddSingleton<Obrl.Web.Services.Email.UnsubscribeTokens>();
builder.Services.AddScoped<Obrl.Web.Services.Email.DigestSender>();
builder.Services.AddHostedService<Obrl.Web.Services.Email.DigestWorker>();
builder.Services.AddHttpContextAccessor();

// Keys that protect sign-in cookies and 2FA tokens are kept on disk, so they survive restarts. They are not
// encrypted, so when the library is on another server (CacheRoot set to a local folder) they stay on this one.
builder.Services.AddDataProtection()
    .SetApplicationName("OBRL")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(
        Path.GetFullPath(string.IsNullOrWhiteSpace(obrl.CacheRoot) ? obrl.StorageRoot : obrl.CacheRoot), "keys")));
builder.Services.AddMemoryCache();

// ---------- Database ----------
builder.Services.AddDbContext<ObrlDbContext>(o =>
    o.UseNpgsql(config.GetConnectionString("Default")));

// ---------- Accounts ----------
builder.Services
    .AddDefaultIdentity<ApplicationUser>(o =>
    {
        // Length beats complexity rules (NIST 800-63B); common passwords are rejected separately.
        o.Password.RequiredLength = 12;
        o.Password.RequiredUniqueChars = 4;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireNonAlphanumeric = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        o.Lockout.AllowedForNewUsers = true;
        o.User.RequireUniqueEmail = true;
        o.SignIn.RequireConfirmedAccount = false;
        // Schema version 3 adds the AspNetUserPasskeys table.
        o.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ObrlDbContext>()
    .AddSignInManager<ObrlSignInManager>()
    .AddErrorDescriber<LocalizedIdentityErrors>()
    .AddPasswordValidator<CommonPasswordValidator>();

// Passkeys (WebAuthn): discoverable credentials so members can sign in without typing their email,
// and user verification (fingerprint, face or device PIN) always required, so a passkey counts as two factors.
builder.Services.Configure<IdentityPasskeyOptions>(o =>
{
    o.ServerDomain = string.IsNullOrWhiteSpace(obrl.PasskeyServerDomain) ? null : obrl.PasskeyServerDomain;
    o.ResidentKeyRequirement = "required";
    o.UserVerificationRequirement = "required";
});

builder.Services.Configure<SecurityStampValidatorOptions>(o =>
{
    o.ValidationInterval = TimeSpan.FromMinutes(5);
    // Every few minutes Identity rebuilds the sign-in from the database. Carry OBRL's session id over,
    // or the single-session check sees a session without one and signs the member out mid-read.
    o.OnRefreshingPrincipal = SessionRules.KeepSessionClaims;
});
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "obrl.auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.SlidingExpiration = true;
    o.LoginPath = "/Identity/Account/Login";
    o.AccessDeniedPath = "/Identity/Account/AccessDenied";
    o.Events.OnSigningIn = SessionRules.OnSigningIn;
    o.Events.OnValidatePrincipal = SessionRules.ValidatePrincipal;
});
// The idle limit is an Admin setting, so the cookie expiry is read from it whenever the options are (re)built.
builder.Services.AddSingleton<IdleTimeout>();
builder.Services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
    .Configure<IdleTimeout>((o, idle) => o.ExpireTimeSpan = idle.Span);
builder.Services.AddTransient<IEmailSender, LogOnlyEmailSender>();

builder.Services.AddAuthorizationBuilder()
    // OBRL is login-only: every page needs a signed-in user unless it says otherwise.
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(Policies.CanContribute, p => p.RequireRole(Roles.Contributor, Roles.Moderator, Roles.Admin))
    .AddPolicy(Policies.CanModerate, p => p.RequireRole(Roles.Moderator, Roles.Admin))
    .AddPolicy(Policies.AdminOnly, p => p.RequireRole(Roles.Admin));

builder.Services.AddAntiforgery(o => o.HeaderName = "X-CSRF-TOKEN");
// ---------- Interface languages ----------
// Text lives in Resources/SharedResource.{language}.resx; see Localization/Languages.cs to add a language.
builder.Services.AddLocalization(o => o.ResourcesPath = "Resources");
builder.Services.AddTransient<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.Mvc.MvcOptions>, LocalizedMvcOptions>();
builder.Services.Configure<RequestLocalizationOptions>(o =>
{
    string[] codes = [.. Languages.All.Select(l => l.Code)];
    o.SetDefaultCulture(Languages.Default).AddSupportedCultures(codes).AddSupportedUICultures(codes);
    // The member's choice (a cookie, set again from their account at every sign-in), else the browser's language.
    o.RequestCultureProviders = [new CookieRequestCultureProvider(), new AcceptLanguageHeaderRequestCultureProvider()];
});

builder.Services.AddControllersWithViews()
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(o => o.DataAnnotationLocalizerProvider = (_, f) => f.Create(typeof(Obrl.Web.SharedResource)));
builder.Services.AddRazorPages()
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(o => o.DataAnnotationLocalizerProvider = (_, f) => f.Create(typeof(Obrl.Web.SharedResource)));

// ---------- Uploads ----------
var maxUpload = obrl.MaxUploadMegabytes * 1024L * 1024L;
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUpload);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxUpload + 1024 * 1024);

// ---------- Reader rate limits ----------
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("reader", http =>
    {
        var key = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.Connection.RemoteIpAddress?.ToString() ?? "anon";
        return RateLimitPartition.Get(key, _ => RateLimiter.CreateChained(
            new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
            {
                PermitLimit = obrl.ReaderRequestsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0,
            }),
            new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
            {
                PermitLimit = obrl.ReaderRequestsPerHour,
                Window = TimeSpan.FromHours(1),
                SegmentsPerWindow = 12,
                QueueLimit = 0,
            })));
    });
    // Comments, ratings, reports and board posts: enough for a lively discussion, too few for spam.
    o.AddPolicy("posting", http =>
    {
        var key = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.Connection.RemoteIpAddress?.ToString() ?? "anon";
        return RateLimitPartition.Get(key, _ => RateLimiter.CreateChained(
            new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0,
            }),
            new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromHours(1),
                SegmentsPerWindow = 12,
                QueueLimit = 0,
            })));
    });
    o.OnRejected = async (ctx, ct) =>
    {
        var userId = ctx.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        await ctx.HttpContext.RequestServices.GetRequiredService<ActivityLog>()
            .WriteAsync(ActivityTypes.RateLimited, userId, data: new { path = ctx.HttpContext.Request.Path.Value }, ct: ct);
    };
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var app = builder.Build();

await Seeder.RunAsync(app.Services);
using (var scope = app.Services.CreateScope())
{
    var startupDb = scope.ServiceProvider.GetRequiredService<ObrlDbContext>();
    await app.Services.GetRequiredService<IdleTimeout>().LoadAsync(startupDb, obrl.IdleTimeoutMinutes);
    await app.Services.GetRequiredService<Lending>().LoadAsync(startupDb);
    await app.Services.GetRequiredService<Obrl.Web.Services.Email.EmailSettings>().LoadAsync(startupDb);
}

// ---------- Pipeline ----------
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.Use(async (http, next) =>
{
    var h = http.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "same-origin";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    h.ContentSecurityPolicy =
        "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; script-src 'self'; " +
        "font-src 'self'; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    await next();
});

// Accounts are created by admins only: Identity's self-service registration and account deletion are switched off.
string[] blockedIdentityPages =
[
    "/Identity/Account/Register", "/Identity/Account/RegisterConfirmation", "/Identity/Account/ExternalLogin",
    "/Identity/Account/ResendEmailConfirmation", "/Identity/Account/ForgotPassword", "/Identity/Account/Manage/DeletePersonalData",
    "/Identity/Account/Manage/ExternalLogins", "/Identity/Account/Manage/Disable2fa",
];
app.Use(async (http, next) =>
{
    if (blockedIdentityPages.Any(p => http.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)))
    {
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

// In production nginx serves HTTPS and redirects plain HTTP itself. Locally the app runs on plain HTTP only,
// where the redirect has no HTTPS port to go to and only logs a warning.
if (!app.Environment.IsDevelopment()) app.UseHttpsRedirection();
app.UseRouting();
app.UseRequestLocalization();
app.UseAuthentication();
app.Use(SessionRules.Enforce);
app.UseAuthorization();
app.UseRateLimiter();

app.MapStaticAssets().AllowAnonymous();
app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}").WithStaticAssets();
app.MapRazorPages().WithStaticAssets();

app.Run();

public partial class Program;
