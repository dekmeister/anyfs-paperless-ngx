using System.Runtime.CompilerServices;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// A Paperless-ngx server (type <c>paperless</c>), read-only, through its REST API with an API token:
/// <code>
/// Paperless.md                                   the server, the account, what is shown and what is left out
/// All/2026/2026-03-14 Invoice March (1234)/      every document, by the year it was created:
///     scan_0001.pdf                                its original, as uploaded
///     archive.pdf                                  the archived PDF/A, where Paperless made one
///     content.txt                                  its text, as Paperless extracted it
///     document.md                                  its metadata, notes and text
/// By tag/Electronics/Datasheets/…                a folder per tag, a child tag's inside its parent's
/// By correspondent/…  By document type/…  Saved views/…
/// </code>
/// Everything above a document's folder is made from the document index (<see cref="PlIndex"/>) in memory; a document's
/// folder needs its details (its files' sizes), read once per version of the document. Listings are kept
/// (<see cref="KeptListings"/>): a walk every few minutes refreshes the index, a few requests where nothing changed, and
/// lists again only the folders it changed.
/// </summary>
public sealed class PaperlessSource : SourceBase, ICountable
{
    private readonly PaperlessSettings _settings;
    private readonly Func<HttpMessageHandler>? _handler;
    private readonly string? _stateDirectory;
    private readonly TimeZoneInfo _zone;
    private readonly CancellationTokenSource _stopping = new();
    private PlApi? _api;
    private PlIndex? _index;
    private KeptListings? _kept;
    private SpoolCache? _spool;
    private PlTree? _tree;
    private string? _user;
    private Task? _background;
    private Timer? _saving;

    public PaperlessSource(PaperlessSettings settings)
        : this(settings, handler: null)
    {
    }

    /// <summary>For tests: requests through <paramref name="handler"/>, the index saved in <paramref name="stateDirectory"/>, times written in <paramref name="zone"/>.</summary>
    internal PaperlessSource(PaperlessSettings settings, Func<HttpMessageHandler>? handler, string? stateDirectory = null, TimeZoneInfo? zone = null)
    {
        _settings = settings;
        _handler = handler;
        _stateDirectory = stateDirectory;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public override SourceCapabilities Capabilities => new(CanWrite: false, CaseInsensitive: true);

    // the tile follows each refresh of the index as it ends, not the calls made of the source, most of which ask nothing
    protected override bool HealthFollowsCalls => false;

    private PlApi Api => _api ?? throw VfsException.Unavailable("Paperless has not been opened yet");

    internal PlIndex Index => _index ?? throw VfsException.Unavailable("Paperless has not been opened yet");

    private KeptListings Kept => _kept ?? throw VfsException.Unavailable("Paperless has not been opened yet");

    private Uri Server => Api.Server;

    private string StateDirectory => _stateDirectory ?? Context.StateDirectory;

    private string IndexFile => Path.Combine(StateDirectory, "index.json.gz");

    /// <summary>What the saved index and listings were saved for: the server, the account, the settings that shape the tree, the formats.</summary>
    private string SaveKey => $"{Server.AbsoluteUri}|{_user}|{_settings.Shape}|md{PlDocuments.Format}|api{Api.Version}";

    protected override async Task OnInitialiseAsync(CancellationToken ct)
    {
        var url = _settings.Url ?? throw new SourceFailedException("The address is not an http or https address.", permanent: true);
        var token = _settings.Token ?? throw new SourceFailedException("No API token is set: Paperless's My Profile page has one.", permanent: true);
        _api = new PlApi(url, token, _handler?.Invoke() ?? PlApi.CreateHandler(_settings.TrustAnyCertificate, Context.UpstreamWatcher), _settings.RequestsAtOnce);
        Context.ReportProgress($"Signing in to {url.Host}");
        try
        {
            // one document's id: that the token is taken, that the account may view documents, and which version the server reads
            await _api.CountAsync("documents/", "fields=id", ct).ConfigureAwait(false);
        }
        catch (VfsException ex) when (ex.Error is VfsError.AccessDenied or VfsError.NotSupported or VfsError.NotFound)
        {
            throw new SourceFailedException(ex.Error == VfsError.NotFound ? $"{url} shows no Paperless-ngx API ({ex.Message})." : ex.Message, permanent: true, ex);
        }
        catch (VfsException ex)
        {
            throw new SourceFailedException($"Could not reach {url.Host}: {ex.Message}", permanent: false, ex);
        }

        _user = await UserAsync(ct).ConfigureAwait(false);
        _index = new PlIndex(_api, Logger);
        _index.Changed += OnCatalog;
        _spool = new SpoolCache(Path.Combine(Context.CacheDirectory, "spool"), logger: Logger);
        if (_index.Load(IndexFile, SaveKey) && _index.Current is { } saved)
        {
            OnCatalog(saved);
        }

        _kept = new KeptListings(ListFolderAsync, Counters, Logger, new KeptListingsOptions
        {
            Keep = _settings.Keeps,
            Unsaved = why => HoldDegraded("listings", why),
            UnkeptFor = TimeSpan.FromSeconds(2),
            WalkEvery = _settings.WalkEvery,
            Parallelism = 8,
            MaxInFlight = 16,
            StampOf = StampAsync,
            KeepFailures = true,
            Name = "paperless",
            SaveTo = _settings.Keeps ? Path.Combine(StateDirectory, "listings.json.gz") : null,
            SaveKey = SaveKey,
        });

        if (_index.Current is null)
        {
            // nothing saved: the first read of the index, before the first folder is asked for
            Context.ReportProgress($"Reading {url.Host}'s document list");
            try
            {
                await _index.RefreshAsync(ct).ConfigureAwait(false);
            }
            catch (VfsException ex)
            {
                throw new SourceFailedException($"Reading {url.Host}'s document list: {ex.Message}", permanent: false, ex);
            }
        }
        else
        {
            // what was saved answers at once; the first walk brings it up to date
            _ = _index.RefreshAsync(_stopping.Token).ContinueWith(t => Failed(t.Exception!), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        if (_settings.Keeps)
        {
            _kept.StartWalksOfHeld();
        }

        _saving = new Timer(_ => Save(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        if (_settings.ReadSizesInBackground)
        {
            _background = Task.Run(() => ReadAllDetailsAsync(_stopping.Token));
        }

        Logger.LogInformation("paperless: serving {Server} (Paperless-ngx {Release}, API {Api}) as {User}", url, _api.ServerVersion, _api.Version, _user);
    }

    /// <summary>The account's name, from its profile; null where the profile cannot be read (a token that may not).</summary>
    private async Task<string?> UserAsync(CancellationToken ct)
    {
        try
        {
            using var profile = await Api.GetJsonAsync("profile/", ct).ConfigureAwait(false);
            var root = profile.RootElement;
            var full = $"{PlJson.Str(root, "first_name")} {PlJson.Str(root, "last_name")}".Trim();
            var name = PlJson.Str(root, "username");
            return full.Length > 0 && name is { Length: > 0 } ? $"{full} ({name})" : name ?? (full.Length > 0 ? full : null);
        }
        catch (VfsException ex)
        {
            Logger.LogDebug(ex, "paperless: the profile could not be read");
            return null;
        }
    }

    private void OnCatalog(PlCatalog catalog)
    {
        var tree = PlTree.Build(catalog, _settings);
        Volatile.Write(ref _tree, tree);
        Counters.Set(tree.Count.Files, tree.Count.Folders, EnumerationState.Complete);
        MarkHealthy();
    }

    private void Failed(Exception ex)
    {
        var host = _settings.Url?.Host ?? "Paperless";
        Logger.LogWarning(ex, "paperless: refreshing {Host} failed", host);
        MarkDegraded($"{host}: refresh failed: {(ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message)}");
    }

    /// <summary>
    /// The root's stamp, for a walk: the refresh itself. Where the catalog comes out as it was, the walk keeps every listing;
    /// where it changed, the walk lists again the folders held, from memory. Below the root there are no stamps of their own.
    /// </summary>
    private async ValueTask<string?> StampAsync(string path, string? held, CancellationToken ct)
    {
        if (path.Length != 0)
        {
            return null;
        }

        try
        {
            return (await Index.RefreshAsync(ct).ConfigureAwait(false)).Stamp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failed(ex);
            throw;
        }
    }

    /// <summary>The tree as it stands; the first read of the index waited for, and, with listings not kept, a refresh begun where it is old.</summary>
    private async Task<PlTree> TreeAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _tree) is null)
        {
            await Index.GetAsync(ct).ConfigureAwait(false);
        }

        if (!_settings.Keeps)
        {
            Index.RefreshIfOlder(_settings.Refresh);
        }

        return Volatile.Read(ref _tree) ?? throw VfsException.Unavailable("Paperless's document list has not been read yet");
    }

    public override async IAsyncEnumerable<VfsEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        var canonical = await CanonicalAsync(VfsPath.Normalize(path), ct).ConfigureAwait(false);
        foreach (var entry in await Kept.Cache.GetAsync(canonical, ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    public override async Task<VfsEntry?> StatAsync(string path, CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        if (path.Length == 0)
        {
            return VfsEntry.Directory("");
        }

        string canonical;
        try
        {
            canonical = await CanonicalAsync(path, ct).ConfigureAwait(false);
        }
        catch (VfsException ex) when (ex.Error is VfsError.NotFound or VfsError.NotADirectory)
        {
            return null;
        }

        return await Kept.Cache.StatAsync(canonical, ct, StringComparison.OrdinalIgnoreCase).ConfigureAwait(false);
    }

    public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        if (mode.IsWrite())
        {
            throw VfsException.NotSupported("writing to a Paperless source");
        }

        var tree = await TreeAsync(ct).ConfigureAwait(false);
        var canonical = await CanonicalAsync(path, ct).ConfigureAwait(false);
        var segments = VfsPath.Split(canonical);
        if (segments.Length == 1 && segments[0] == PlDocuments.InfoFile)
        {
            return new BytesVfsFile(Info(tree));
        }

        if (segments.Length < 2 || DocumentAt(tree, VfsPath.Parent(canonical)) is not { } document)
        {
            throw await IsFolderAsync(canonical, ct).ConfigureAwait(false) ? VfsException.IsADirectory(path) : VfsException.NotFound(path);
        }

        var kind = tree.Files(document).FirstOrDefault(f => f.Name.Equals(segments[^1], StringComparison.OrdinalIgnoreCase)).Kind;
        try
        {
            switch (kind)
            {
                case PlFileKind.Text:
                case PlFileKind.Markdown:
                    var text = await Index.TextAsync(document, ct, _settings.Refresh).ConfigureAwait(false);
                    if (text.Modified > document.Modified)
                    {
                        // changed since the list was read: served as it is now, and the listings put right by a refresh
                        Index.RefreshIfOlder(TimeSpan.Zero);
                    }

                    return new BytesVfsFile(kind == PlFileKind.Text
                        ? System.Text.Encoding.UTF8.GetBytes(text.Content)
                        : PlDocuments.Markdown(document, tree.Catalog, Server, text.Content, _zone));
                default:
                    var details = await Index.DetailsAsync(document, ct).ConfigureAwait(false);
                    var archive = kind == PlFileKind.Archive;
                    var length = archive ? details.ArchiveSize ?? throw VfsException.NotFound(path) : details.OriginalSize;
                    var relative = archive ? $"documents/{document.Id}/download/" : $"documents/{document.Id}/download/?original=true";
                    var spool = _spool ?? throw VfsException.Unavailable("Paperless has not been opened yet");
                    return await spool.OpenAsync($"{Server.Host}|{document.Id}|{details.Modified.UtcTicks}|{(archive ? "a" : "o")}|{length}", length, t => Api.OpenAsync(relative, t), ct).ConfigureAwait(false);
            }
        }
        catch (VfsException ex) when (ex.Error == VfsError.NotFound)
        {
            // deleted since the list was read: let go of what is held of it, and put the listings right
            Index.Forget(document.Id);
            Index.RefreshIfOlder(TimeSpan.Zero);
            throw VfsException.NotFound(path);
        }
    }

    /// <summary>One walk now, by the stamps (a test's: the walks come by the clock). Where the root's stamp holds, nothing is listed.</summary>
    internal Task<bool> WalkAsync(CancellationToken ct) => Kept.WalkAsync(Counters, full: false, ct);

    /// <summary>The count is the tree's, made from the index: no request per document (spec §6.7).</summary>
    public async Task CountFilesAsync(CancellationToken ct)
    {
        var tree = await TreeAsync(ct).ConfigureAwait(false);
        Counters.Set(tree.Count.Files, tree.Count.Folders, EnumerationState.Complete);
    }

    public override async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_saving is not null)
        {
            await _saving.DisposeAsync().ConfigureAwait(false);
        }

        if (_background is not null)
        {
            try
            {
                await _background.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_kept is not null)
        {
            await _kept.DisposeAsync().ConfigureAwait(false);
        }

        if (_index is not null && _api is not null)
        {
            Save();
        }

        if (_spool is not null)
        {
            await _spool.DisposeAsync().ConfigureAwait(false);
        }

        _api?.Dispose();
        _stopping.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void Save()
    {
        try
        {
            _index?.Save(IndexFile, SaveKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.LogWarning(ex, "paperless: the index could not be saved");
        }
    }

    /// <summary>For the background setting: every document's details, the newest first, a few at a time.</summary>
    private async Task ReadAllDetailsAsync(CancellationToken ct)
    {
        try
        {
            var catalog = await Index.GetAsync(ct).ConfigureAwait(false);
            var documents = catalog.Documents.Values.OrderByDescending(d => d.Modified).ToList();
            var done = 0;
            foreach (var chunk in documents.Chunk(PlIndex.TextsAtOnce))
            {
                await Index.DetailsOfAsync(chunk, ct).ConfigureAwait(false);
                done += chunk.Length;
                Context.ReportProgress($"Reading documents' sizes: {done:N0} of {documents.Count:N0}", (double)done / documents.Count);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "paperless: reading every document's sizes stopped");
        }
    }

    // ---- the tree

    /// <summary>
    /// A folder's listing, for the listings' cache: one of the tree's folders from memory, or a document's folder, whose
    /// files' sizes are the document's details (read where they are not held).
    /// </summary>
    private async IAsyncEnumerable<VfsEntry> ListFolderAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        var tree = await TreeAsync(ct).ConfigureAwait(false);
        if (tree.Folder(path) is { } listing)
        {
            foreach (var child in listing.Children)
            {
                yield return Entry(tree, child);
            }

            yield break;
        }

        if (DocumentAt(tree, VfsPath.Parent(path), VfsPath.Name(path)) is not { } document)
        {
            throw await IsFileAsync(path, ct).ConfigureAwait(false) ? VfsException.NotADirectory(path) : VfsException.NotFound(path);
        }

        var details = await Index.DetailsAsync(document, ct).ConfigureAwait(false);
        foreach (var (name, kind) in tree.Files(document))
        {
            var length = kind switch
            {
                PlFileKind.Original => details.OriginalSize,
                PlFileKind.Archive => details.ArchiveSize ?? 0,
                PlFileKind.Text => details.ContentBytes,
                _ => PlDocuments.MarkdownLength(document, tree.Catalog, Server, details, _zone),
            };
            yield return VfsEntry.File(name, length, document.Modified, document.Added ?? document.Modified, VfsAttributes.ReadOnly);
        }
    }

    private VfsEntry Entry(PlTree tree, PlChild child) => child.Kind switch
    {
        PlKind.Info => VfsEntry.File(child.Name, Info(tree).Length, null, null, VfsAttributes.ReadOnly),
        PlKind.Document when tree.Catalog.Documents.TryGetValue(child.Id, out var d) => VfsEntry.Directory(child.Name, d.Modified, d.Added) with { Key = $"d|{d.Id}|{d.Modified.UtcTicks}" },
        _ => VfsEntry.Directory(child.Name),
    };

    private byte[] Info(PlTree tree) => PlDocuments.Info(tree.Catalog, Server, Api.ServerVersion, Api.Version, _user, tree.Shown);

    /// <summary>
    /// The document whose folder is <paramref name="name"/> in the tree's folder <paramref name="parent"/>: as the tree now
    /// names it, or as a listing held from before names it (a title changed since, its folder by its id all the same).
    /// </summary>
    private PlDocument? DocumentAt(PlTree tree, string parent, string name)
    {
        if (tree.Folder(parent) is not { } listing)
        {
            return null;
        }

        if (listing.Find(name) is { Kind: PlKind.Document } child)
        {
            return tree.Catalog.Documents.GetValueOrDefault(child.Id);
        }

        return PlDocuments.IdOf(name) is { } id && tree.Catalog.Documents.TryGetValue(id, out var d)
            && _kept?.Cache.Held(parent)?.Any(e => e.IsDirectory && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == true
            ? d
            : null;
    }

    private PlDocument? DocumentAt(PlTree tree, string folderPath) => DocumentAt(tree, VfsPath.Parent(folderPath), VfsPath.Name(folderPath));

    /// <summary>
    /// The path as the tree names it, each segment found in either case: the cache keeps one listing per folder, whatever
    /// case a client asks in. A document's file is found among its folder's files' names.
    /// </summary>
    private async Task<string> CanonicalAsync(string path, CancellationToken ct)
    {
        if (path.Length == 0)
        {
            return path;
        }

        var tree = await TreeAsync(ct).ConfigureAwait(false);
        var at = "";
        var segments = VfsPath.Split(path);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            string? name = null;
            if (tree.Folder(at) is { } listing)
            {
                name = listing.Find(segment)?.Name ?? (DocumentAt(tree, at, segment) is not null ? segment : null);
            }
            else if (DocumentAt(tree, at) is { } document && i == segments.Length - 1)
            {
                name = tree.Files(document).Select(f => f.Name).FirstOrDefault(n => n.Equals(segment, StringComparison.OrdinalIgnoreCase));
            }
            else if (DocumentAt(tree, at) is not null)
            {
                throw VfsException.NotADirectory(path);
            }

            at = name is null ? throw VfsException.NotFound(path) : at.Length == 0 ? name : $"{at}/{name}";
        }

        return at;
    }

    private async Task<bool> IsFolderAsync(string path, CancellationToken ct)
    {
        var tree = await TreeAsync(ct).ConfigureAwait(false);
        return tree.Folder(path) is not null || DocumentAt(tree, path) is not null;
    }

    private async Task<bool> IsFileAsync(string path, CancellationToken ct)
    {
        var tree = await TreeAsync(ct).ConfigureAwait(false);
        return path == PlDocuments.InfoFile || (DocumentAt(tree, VfsPath.Parent(path)) is { } d && tree.Files(d).Any(f => f.Name.Equals(VfsPath.Name(path), StringComparison.OrdinalIgnoreCase)));
    }
}
