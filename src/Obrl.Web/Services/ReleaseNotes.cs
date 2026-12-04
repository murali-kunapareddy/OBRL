namespace Obrl.Web.Services;

/// <summary>One release on the version history page (/versions), newest first.</summary>
public sealed record Release(string Version, DateOnly Date, string Title, string[] Changes);

/// <summary>
/// The version history shown when a member clicks the version in the footer. Add a release at the top of
/// <see cref="All"/> whenever <c>&lt;ObrlVersion&gt;</c> changes or a notable update ships. The text is interface
/// text: add every new title and change to each <c>Resources/SharedResource.{language}.resx</c> (the localization
/// test lists any that are missing).
/// </summary>
public static class ReleaseNotes
{
    public static readonly IReadOnlyList<Release> All =
    [
        new("1.4.1", new DateOnly(2026, 12, 4), "Find books by author and publisher",
        [
            "The library lists Authors and Publishers below Categories, the 25 with the most books first, with the number of books next to each.",
            "Click an author or publisher to see their books. It works together with a category, and clicking it again, or the x on the filter above the books, removes it.",
            "Type in the box above each list to narrow it. From 3 letters on, every author or publisher with those letters in the name is shown, not just the top 25.",
            "Author and publisher names show in your language where they were entered in it.",
        ]),
        new("1.4", new DateOnly(2026, 12, 4), "Email digests and your email choices",
        [
            "A daily email lists the books added to the library the day before. It only goes out on days when books were added.",
            "A weekly digest (Mondays) and a monthly digest (the 1st): new books, your subscriptions, reading and finished books, the most read, most subscribed and top rated books, and the library in numbers.",
            "Choose the emails you want on the new Email notifications page in the menu. Every scheduled email has an unsubscribe link.",
            "Admins turn each scheduled email on or off for the whole library, pick the hour they go out, and can send themselves a preview, under Admin > Settings.",
            "The welcome email for new members has step-by-step instructions for setting up the account.",
        ]),
        new("1.3", new DateOnly(2026, 12, 2), "Bulk upload and publishing",
        [
            "Admins can upload many books at once under Admin > Bulk upload. Each file becomes a draft titled after its file name, and the details can be filled in later.",
            "Books that Moderators and Admins upload start as drafts that only they can see. Publish a book to put it in the library, or unpublish it to hide it again.",
            "Publish or unpublish many books at once from All books, and see every draft under Drafts.",
        ]),
        new("1.2", new DateOnly(2026, 11, 13), "Phones and tablets, library charts and publisher names in other languages",
        [
            "OBRL works on phones and tablets: the side menu opens from a button at the top or from More at the bottom, and the library's categories fold away under one button.",
            "The reader fits phones: page turning sits at the bottom within reach of a thumb, pinch to zoom a page, tap the left or right edge to turn the page, and tap the middle to hide the bars.",
            "The library shows how many books each category has, and the total next to All books.",
            "Library at a glance: charts of books by language, the top 10 publishers and categories, and the most read and top rated books.",
            "Publisher names can be entered in Telugu and Kannada, on the book form or under Admin > Book lists. Readers see the English name where none was entered.",
            "Admin > Book lists has add and edit pages for languages and publishers.",
            "After editing a book, you go back to the page you started from.",
        ]),
        new("1.1", new DateOnly(2026, 11, 6), "Book language, publisher and year, and email",
        [
            "Books have a language, a publisher and a year of publication. Uploaders pick the language from a list Admins keep under Admin > Book lists, and pick a publisher or type a new one.",
            "Moderators and Admins get an email when a book is uploaded.",
            "New members get an email with their temporary password and a sign-in link. At first sign-in they choose their own password, then set up an authenticator app or a passkey.",
            "Admins choose which emails go out, and can send themselves a test email, under Admin > Settings.",
        ]),
        new("1.1", new DateOnly(2026, 11, 5), "Book limits and cover cropping",
        [
            "Users and Contributors can be subscribed to up to 5 books at a time. Moderators and Admins have no limit.",
            "Book subscriptions last 30 days, and Admins can change the length under Admin > Settings. Contributors read the books they uploaded with no subscription and no end date.",
            "Category subscriptions now mean following: the category's new books show on the dashboard, and each book is subscribed to on its own.",
            "Crop and adjust a cover before saving it: zoom, turn, straighten, mirror, brightness, contrast and colour. Works for your own image and for a page of the book.",
            "This version history, opened from the version number in the footer.",
            "The library folder can live on another server (an NFS or SMB share), with the page cache kept on the local disk.",
        ]),
        new("1.0", new DateOnly(2026, 11, 4), "Covers and categories in other languages",
        [
            "Uploaders can add their own cover image, or pick a page of the book as the cover.",
            "Category names and descriptions can be entered in Telugu and Kannada as well as English.",
        ]),
        new("1.0", new DateOnly(2026, 11, 4), "Book details in other languages and a footer",
        [
            "The title, author and description of a book can be entered in every interface language. Search matches all of them.",
            "A footer on every page with the copyright, Terms & Conditions and the version.",
        ]),
        new("1.0", new DateOnly(2026, 11, 3), "English, Telugu and Kannada",
        [
            "The whole interface is available in English, Telugu and Kannada. The choice is saved on the account.",
        ]),
        new("1.0", new DateOnly(2026, 11, 3), "Fewer sign-outs and an idle time setting",
        [
            "Members are no longer signed out while reading.",
            "Admins choose how long members can be inactive before they are signed out, and a notice comes one minute before.",
        ]),
        new("1.0", new DateOnly(2026, 11, 2), "Passkeys",
        [
            "Sign in with a passkey (fingerprint, face or device PIN) instead of a password and code.",
        ]),
        new("1.0", new DateOnly(2026, 11, 2), "Message board, ratings, comments and search",
        [
            "Books from Contributors wait for a Moderator's approval.",
            "Ratings from 1 to 5 stars, comments with replies, and reporting.",
            "A message board, the Most read and Top rated shelves, and full-text search.",
        ]),
        new("1.0", new DateOnly(2026, 11, 2), "First release",
        [
            "A login-only library with nested categories, subscriptions and uploads in PDF, Word, EPUB, text and more.",
            "A reader that never sends the book file: watermarked page pictures for PDF and Word, reflowing text for EPUB and text files.",
            "Required strong sign-in, one session per account, a disclaimer to accept, and an activity history.",
        ]),
    ];

    /// <summary>Every title and change, for the localization test.</summary>
    public static IEnumerable<string> Text => All.SelectMany(r => r.Changes.Prepend(r.Title)).Distinct();
}
