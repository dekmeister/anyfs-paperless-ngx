using AnyFS.Sdk;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// One Paperless-ngx server, read through its REST API with an API token: every document the token's user can see, as a
/// folder of its files, reached by the year it was created, its tags, its correspondent, its type and the saved views.
/// </summary>
public sealed class PaperlessSettings
{
    [Setting("Address", Required = true, Primary = true, Order = 0, Placeholder = "https://paperless.example.com",
        Hint = "The Paperless-ngx server's address as the browser shows it. A server in a folder (https://example.com/paperless) is given with its folder.")]
    public string Address { get; set; } = "";

    [Setting("API token", Secret = true, Required = true, Order = 1, Kind = SettingKind.Password,
        Hint = "From Paperless: My Profile, API Auth Token. The source sees what that user sees. It only ever reads, but a token from a user with view permissions alone cannot change anything either.")]
    public string? ApiToken { get; set; }

    [Setting("Archive version", Order = 2, Hint = "Each document's archive.pdf, the searchable PDF/A Paperless made, where it made one.")]
    public bool ArchiveVersion { get; set; } = true;

    [Setting("Text", Order = 3, Hint = "Each document's content.txt: the text Paperless extracted or read by OCR, as Paperless holds it.")]
    public bool Text { get; set; } = true;

    [Setting("By tag", Order = 4, Hint = "A By tag folder: a folder per tag, a tag with tags below it holding theirs as folders.")]
    public bool ByTag { get; set; } = true;

    [Setting("By correspondent", Order = 5, Hint = "A By correspondent folder: a folder per correspondent.")]
    public bool ByCorrespondent { get; set; } = true;

    [Setting("By document type", Order = 6, Hint = "A By document type folder: a folder per document type.")]
    public bool ByDocumentType { get; set; } = true;

    [Setting("Saved views", Order = 7, Hint = "A Saved views folder: a folder per saved view this user can see, holding the documents it shows.")]
    public bool SavedViews { get; set; } = true;

    [Setting("Use Paperless's answers for (seconds)", Advanced = true, Order = 8,
        Hint = "How long a document's text and sizes, once read, are used before they are asked for again when a file is opened. With folder listings kept, folders are checked for changes by the walks (below), not by this. 0 asks every time.")]
    public int RefreshSeconds { get; set; } = 60;

    [Setting(KeptListings.KeepSetting, Advanced = true, Order = 9,
        Hint = "Answer from what AnyFS last saw of each folder, so folders open at once; a change shows after the next walk (below). Off: the document list is read again when it is older than the time above.")]
    public bool KeepListings { get; set; } = true;

    [Setting(KeptListings.WalkSetting, Advanced = true, Order = 10,
        Hint = "With folder listings kept: how long after one walk the next begins. A walk asks Paperless for the documents changed since the last one, the list of document ids (to see what was deleted), the tags and other lists, and each saved view's documents: a few requests on a quiet server. 0 walks once, at the start.")]
    public int WalkMinutes { get; set; } = 10;

    [Setting("Read every document's sizes in the background", Advanced = true, Order = 11,
        Hint = "After the start, read each document's text and file sizes, a few at a time, so every document's folder opens at once. Off: each is read when its folder is first opened (up to three requests).")]
    public bool ReadSizesInBackground { get; set; }

    [Setting("Requests at a time", Advanced = true, Order = 12, Hint = "How many requests AnyFS has open with the server at once. Kept low: a document's text can be megabytes.")]
    public int Concurrency { get; set; } = 4;

    [Setting("Trust any certificate", Advanced = true, Order = 13,
        Hint = "Accept the server's HTTPS certificate whatever it is (a server with a self-signed one). Off for a real server.")]
    public bool TrustAnyCertificate { get; set; }

    /// <summary>The address tidied (<see cref="Tidy"/>), or null while it is no http(s) address.</summary>
    internal Uri? Url => Tidy(Address);

    internal string? Token => string.IsNullOrWhiteSpace(ApiToken) ? null : ApiToken.Trim();

    internal TimeSpan Refresh => TimeSpan.FromSeconds(Math.Clamp(RefreshSeconds, 0, 86_400));

    internal bool Keeps => KeepListings;

    internal TimeSpan WalkEvery => TimeSpan.FromMinutes(Math.Clamp(WalkMinutes, 0, 7 * 24 * 60));

    internal int RequestsAtOnce => Math.Clamp(Concurrency, 1, 16);

    /// <summary>The settings that shape the tree, as one string: listings saved under another are not read back.</summary>
    internal string Shape => $"{ArchiveVersion}|{Text}|{ByTag}|{ByCorrespondent}|{ByDocumentType}|{SavedViews}";

    // the web app's own routes: an address pasted from one of its pages is cut back to the server's
    private static readonly string[] AppRoutes =
    [
        "api", "documents", "dashboard", "view", "tags", "correspondents", "documenttypes", "storagepaths", "customfields",
        "savedviews", "settings", "accounts", "mail", "tasks", "trash", "workflows", "usersgroups", "search", "login", "logout",
    ];

    /// <summary>
    /// The server's address: https:// where no scheme was given, no query or fragment, an address of one of the web app's
    /// pages (<c>/documents/12/details</c>, <c>/api/</c>) cut back to the server it is on, a slash at the end.
    /// </summary>
    internal static Uri? Tidy(string? address)
    {
        var text = (address ?? "").Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var kept = segments.TakeWhile(s => !AppRoutes.Contains(s, StringComparer.OrdinalIgnoreCase)).ToList();
        var path = "/" + string.Join('/', kept) + (kept.Count > 0 ? "/" : "");
        // Not UriBuilder(scheme, host, port, path): the trimmed AnyFS host does not keep that constructor (MissingMethodException).
        return new UriBuilder(uri.Scheme, uri.Host, uri.Port) { Path = path }.Uri;
    }
}
