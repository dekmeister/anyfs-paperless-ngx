using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// Everything known of the server at one moment: every document the account can see (without its text), the tags,
/// correspondents, document types, storage paths, custom fields and saved views, which documents each view shows, and
/// what could not be read. Not changed once made: a refresh makes another.
/// </summary>
internal sealed record PlCatalog(
    IReadOnlyDictionary<long, PlDocument> Documents,
    IReadOnlyDictionary<long, PlNamed> Tags,
    IReadOnlyDictionary<long, PlNamed> Correspondents,
    IReadOnlyDictionary<long, PlNamed> DocumentTypes,
    IReadOnlyDictionary<long, PlNamed> StoragePaths,
    IReadOnlyDictionary<long, PlCustomField> Fields,
    IReadOnlyList<PlSavedView> Views,
    IReadOnlyDictionary<long, long[]> ViewMembers,
    string[] Withheld,
    string[] LeftOut,
    DateTimeOffset ReadAt,
    DateTimeOffset WholeAt)
{
    public const string TagsPart = "tags";
    public const string CorrespondentsPart = "correspondents";
    public const string DocumentTypesPart = "document_types";
    public const string StoragePathsPart = "storage_paths";
    public const string FieldsPart = "custom_fields";
    public const string ViewsPart = "saved_views";

    private string? _stamp;

    /// <summary>The newest <c>modified</c> held: what the next refresh asks for changes since.</summary>
    public DateTimeOffset? HighWater => Documents.Count == 0 ? null : Documents.Values.Max(d => d.Modified);

    /// <summary>
    /// What every listing depends on, as one string: the documents and their versions, the names, the views' documents and
    /// what is left out. The same after a refresh that found nothing new, so a walk keeps every listing as it is.
    /// </summary>
    public string Stamp => _stamp ??= MakeStamp();

    /// <summary>Whether <paramref name="part"/> (<see cref="TagsPart"/> and the others) could not be read, the account not being let.</summary>
    public bool IsWithheld(string part) => Withheld.Contains(part, StringComparer.Ordinal);

    private string MakeStamp()
    {
        var sb = new StringBuilder();
        foreach (var d in Documents.Values.OrderBy(d => d.Id))
        {
            sb.Append(d.Id).Append(':').Append(d.Modified.UtcTicks).Append(';');
        }

        foreach (var (kind, names) in new[] { ("t", Tags), ("c", Correspondents), ("d", DocumentTypes), ("s", StoragePaths) })
        {
            sb.Append('|').Append(kind);
            foreach (var n in names.Values.OrderBy(n => n.Id))
            {
                sb.Append(n.Id).Append('=').Append(n.Name).Append('^').Append(n.Parent).Append(';');
            }
        }

        sb.Append("|f");
        foreach (var f in Fields.Values.OrderBy(f => f.Id))
        {
            sb.Append(f.Id).Append('=').Append(f.Name).Append('/').Append(f.DataType).Append('/').Append(f.DefaultCurrency);
            foreach (var (id, label) in f.Options.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                sb.Append(',').Append(id).Append('=').Append(label);
            }

            sb.Append(';');
        }

        sb.Append("|v");
        foreach (var v in Views.OrderBy(v => v.Id))
        {
            sb.Append(v.Id).Append('=').Append(v.Name).Append(':');
            foreach (var id in ViewMembers.GetValueOrDefault(v.Id) ?? [])
            {
                sb.Append(id).Append(',');
            }

            sb.Append(';');
        }

        sb.Append("|w").Append(string.Join(',', Withheld)).Append("|l").Append(string.Join('\n', LeftOut));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..32];
    }
}

/// <summary>
/// The document index (spec §6): a <see cref="PlCatalog"/> read whole the first time and then kept up to date by refreshes
/// that ask for the documents changed since the newest held (<c>modified__gt</c>), every document's id (to see what is gone
/// or newly shown), the names, and each saved view's documents; read whole again once a day. Each document's text length
/// and file sizes (<see cref="PlDetails"/>) are read once per version of it. Both are saved in the source's state folder.
/// </summary>
internal sealed class PlIndex
{
    /// <summary>A page of the whole read: documents without their text are a kilobyte or so each.</summary>
    public const int WholePage = 500;

    /// <summary>A page of changed documents.</summary>
    public const int ChangedPage = 100;

    /// <summary>Documents asked for by id in one request, as a batch of texts is (texts can be megabytes each).</summary>
    public const int TextsAtOnce = 25;

    /// <summary>Documents asked for by id in one request, without their text.</summary>
    public const int IdsAtOnce = 100;

    /// <summary>Changes are asked for since the newest held less this, for clocks and transactions that do not quite agree.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromMinutes(2);

    /// <summary>How often the index is read whole again, for what a change of <c>modified</c> does not show.</summary>
    public static readonly TimeSpan ReadWholeEvery = TimeSpan.FromDays(1);

    private const long TextsKept = 64L << 20;

    private readonly PlApi _api;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<long, PlDetails> _details = new();
    private readonly ConcurrentDictionary<long, Task<PlDetails>> _reading = new();
    private readonly TextCache _texts = new(TextsKept);
    private PlCatalog? _catalog;
    private Task<PlCatalog>? _refreshing;
    private bool _dirty;

    public PlIndex(PlApi api, ILogger logger, TimeProvider? time = null)
    {
        _api = api;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The catalog as last read, or null before the first read is in.</summary>
    public PlCatalog? Current => Volatile.Read(ref _catalog);

    /// <summary>Told of each new catalog, after it is in place.</summary>
    public event Action<PlCatalog>? Changed;

    /// <summary>Requests the index has made of the server, for tests.</summary>
    public long Refreshes => Interlocked.Read(ref _refreshes);

    private long _refreshes;

    /// <summary>The catalog: as held, or the first read, waited for.</summary>
    public Task<PlCatalog> GetAsync(CancellationToken ct)
        => Current is { } held ? Task.FromResult(held) : RefreshAsync(ct);

    /// <summary>
    /// A refresh, or the one under way: one at a time, whoever asks. It is the index's, not a caller's: a caller who gives
    /// up leaves it running. A refresh that fails leaves the catalog as it was and throws.
    /// </summary>
    public Task<PlCatalog> RefreshAsync(CancellationToken ct)
    {
        Task<PlCatalog> refreshing;
        lock (_gate)
        {
            refreshing = _refreshing ??= RunAsync();
        }

        return refreshing.WaitAsync(ct);
    }

    /// <summary>Starts a refresh where the catalog is older than <paramref name="age"/>; the callers carry on with what is held.</summary>
    public void RefreshIfOlder(TimeSpan age)
    {
        if (Current is { } held && _time.GetUtcNow() - held.ReadAt >= age)
        {
            _ = RefreshAsync(CancellationToken.None).ContinueWith(t => _logger.LogDebug(t.Exception, "paperless: a refresh behind the answers failed"), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    private async Task<PlCatalog> RunAsync()
    {
        await Task.Yield();
        try
        {
            var old = Current;
            var whole = old is null || _time.GetUtcNow() - old.WholeAt >= ReadWholeEvery;
            var catalog = await ReadAsync(old, whole, CancellationToken.None).ConfigureAwait(false);
            Interlocked.Increment(ref _refreshes);
            Volatile.Write(ref _catalog, catalog);
            foreach (var gone in _details.Keys.Where(id => !catalog.Documents.ContainsKey(id)).ToList())
            {
                _details.TryRemove(gone, out _);
            }

            _dirty = true;
            Changed?.Invoke(catalog);
            return catalog;
        }
        finally
        {
            lock (_gate)
            {
                _refreshing = null;
            }
        }
    }

    /// <summary>The next catalog: the old one brought up to date, or everything read again.</summary>
    private async Task<PlCatalog> ReadAsync(PlCatalog? old, bool whole, CancellationToken ct)
    {
        var withheld = new List<string>();
        var leftOut = new List<string>();
        var tags = NamesAsync("tags/", PlCatalog.TagsPart, withheld, ct);
        var correspondents = NamesAsync("correspondents/", PlCatalog.CorrespondentsPart, withheld, ct);
        var types = NamesAsync("document_types/", PlCatalog.DocumentTypesPart, withheld, ct);
        var paths = NamesAsync("storage_paths/", PlCatalog.StoragePathsPart, withheld, ct);
        var fields = ListPartAsync("custom_fields/", PlCatalog.FieldsPart, PlCustomField.From, withheld, ct);
        var views = ListPartAsync("saved_views/", PlCatalog.ViewsPart, PlSavedView.From, withheld, ct);
        var documents = whole || old is null
            ? await WholeAsync(ct).ConfigureAwait(false)
            : await ChangesAsync(old, ct).ConfigureAwait(false);

        var viewList = (await views.ConfigureAwait(false)).OrderBy(v => v.Id).ToList();
        var members = new ConcurrentDictionary<long, long[]>();
        var shown = new ConcurrentBag<PlSavedView>();
        var unshown = new ConcurrentBag<(long Id, string Sentence)>();
        await Bounded.ForEachAsync(viewList, 4, ct, async (view, t) =>
        {
            if (PlViews.Query(view.Rules, out var why) is not { } query)
            {
                unshown.Add((view.Id, $"The saved view \"{SafeNames.OneLine(view.Name)}\": {why}."));
                return;
            }

            try
            {
                var ids = await _api.ListAllAsync("documents/", $"{query}{(query.Length == 0 ? "" : "&")}fields=id", PlApi.LargestPage, t).ConfigureAwait(false);
                members[view.Id] = ids.Select(e => PlJson.Long(e, "id")).OfType<long>().Where(documents.ContainsKey).Distinct().Order().ToArray();
                shown.Add(view);
            }
            catch (VfsException ex) when (ex.Error is VfsError.NotSupported or VfsError.AccessDenied)
            {
                unshown.Add((view.Id, $"The saved view \"{SafeNames.OneLine(view.Name)}\": Paperless would not list it ({ex.Message})."));
            }
        }).ConfigureAwait(false);
        leftOut.AddRange(unshown.OrderBy(u => u.Id).Select(u => u.Sentence));

        var now = _time.GetUtcNow();
        return new PlCatalog(
            documents,
            await tags.ConfigureAwait(false),
            await correspondents.ConfigureAwait(false),
            await types.ConfigureAwait(false),
            await paths.ConfigureAwait(false),
            (await fields.ConfigureAwait(false)).ToDictionary(f => f.Id),
            shown.OrderBy(v => v.Id).ToList(),
            new Dictionary<long, long[]>(members),
            withheld.Order(StringComparer.Ordinal).ToArray(),
            leftOut.ToArray(),
            now,
            whole || old is null ? now : old.WholeAt);
    }

    /// <summary>Every document, a page of <see cref="WholePage"/> at a time, by id.</summary>
    private async Task<Dictionary<long, PlDocument>> WholeAsync(CancellationToken ct)
    {
        var items = await _api.ListAllAsync("documents/", $"ordering=id&fields={PlDocument.Fields}", WholePage, ct).ConfigureAwait(false);
        var documents = new Dictionary<long, PlDocument>();
        foreach (var d in items.Select(PlDocument.From).OfType<PlDocument>())
        {
            documents[d.Id] = d;
        }

        return documents;
    }

    /// <summary>
    /// The old documents brought up to date: those changed since the newest held (less <see cref="Slack"/>) read again;
    /// those whose ids are no longer listed let go (deleted, or no longer shared with the account); those listed but not
    /// held (restored from the trash, newly shared: neither moves <c>modified</c>) read by id.
    /// </summary>
    private async Task<Dictionary<long, PlDocument>> ChangesAsync(PlCatalog old, CancellationToken ct)
    {
        var documents = new Dictionary<long, PlDocument>(old.Documents);
        var changes = Task.FromResult(new List<JsonElement>());
        if (old.HighWater is { } newest)
        {
            var since = Uri.EscapeDataString((newest - Slack).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture));
            changes = _api.ListAllAsync("documents/", $"ordering=-modified&modified__gt={since}&fields={PlDocument.Fields}", ChangedPage, ct);
        }

        var listed = _api.ListAllAsync("documents/", "ordering=id&fields=id", PlApi.LargestPage, ct);
        foreach (var d in (await changes.ConfigureAwait(false)).Select(PlDocument.From).OfType<PlDocument>())
        {
            documents[d.Id] = d;
        }

        var ids = (await listed.ConfigureAwait(false)).Select(e => PlJson.Long(e, "id")).OfType<long>().ToHashSet();
        foreach (var gone in documents.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            documents.Remove(gone);
        }

        var unheld = ids.Where(id => !documents.ContainsKey(id)).Order().ToList();
        foreach (var chunk in unheld.Chunk(IdsAtOnce))
        {
            var items = await _api.ListAllAsync("documents/", $"id__in={string.Join(',', chunk)}&fields={PlDocument.Fields}", IdsAtOnce, ct).ConfigureAwait(false);
            foreach (var d in items.Select(PlDocument.From).OfType<PlDocument>())
            {
                documents[d.Id] = d;
            }
        }

        return documents;
    }

    private async Task<IReadOnlyDictionary<long, PlNamed>> NamesAsync(string route, string part, List<string> withheld, CancellationToken ct)
        => (await ListPartAsync(route, part, PlNamed.From, withheld, ct).ConfigureAwait(false)).ToDictionary(n => n.Id);

    /// <summary>A whole list of names; empty, and the part noted as withheld, where the account may not read it.</summary>
    private async Task<List<T>> ListPartAsync<T>(string route, string part, Func<JsonElement, T?> parse, List<string> withheld, CancellationToken ct)
        where T : class
    {
        try
        {
            return (await _api.ListAllAsync(route, "", PlApi.LargestPage, ct).ConfigureAwait(false)).Select(parse).OfType<T>().ToList();
        }
        catch (VfsException ex) when (ex.Error is VfsError.AccessDenied or VfsError.NotFound)
        {
            _logger.LogInformation("paperless: {Part} not readable by this account; left out ({Why})", part, ex.Message);
            lock (withheld)
            {
                withheld.Add(part);
            }

            return [];
        }
    }

    /// <summary>The details held for <paramref name="document"/> as it is now, or null.</summary>
    public PlDetails? DetailsHeld(PlDocument document)
        => _details.TryGetValue(document.Id, out var held) && held.Modified >= document.Modified ? held : null;

    /// <summary>
    /// A document's details: as held where they are for its version, else read, once whoever asks: its text (whose length
    /// they keep, and which is kept a while for the open that is likely next), and the lengths of its original and archive
    /// files, as HEAD requests have them, else as its metadata has them.
    /// </summary>
    public Task<PlDetails> DetailsAsync(PlDocument document, CancellationToken ct)
    {
        if (DetailsHeld(document) is { } held)
        {
            return Task.FromResult(held);
        }

        var reading = _reading.GetOrAdd(document.Id, _ => ReadDetailsAsync(document));
        return reading.WaitAsync(ct);
    }

    private async Task<PlDetails> ReadDetailsAsync(PlDocument document)
    {
        await Task.Yield();
        try
        {
            var text = await TextAsync(document, CancellationToken.None).ConfigureAwait(false);
            return await SizesAsync(document, text, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _reading.TryRemove(document.Id, out _);
        }
    }

    /// <summary>
    /// Details for many documents, their texts read <see cref="TextsAtOnce"/> a request: for the background reading of
    /// every document's sizes. Each document's file sizes are still a request or two of their own.
    /// </summary>
    public async Task DetailsOfAsync(IReadOnlyList<PlDocument> documents, CancellationToken ct)
    {
        var wanted = documents.Where(d => DetailsHeld(d) is null).ToList();
        foreach (var chunk in wanted.Chunk(TextsAtOnce))
        {
            ct.ThrowIfCancellationRequested();
            var items = await _api.ListAllAsync("documents/", $"id__in={string.Join(',', chunk.Select(d => d.Id))}&fields=id,modified,content", TextsAtOnce, ct).ConfigureAwait(false);
            var texts = new Dictionary<long, PlText>();
            foreach (var item in items)
            {
                if (PlJson.Long(item, "id") is { } id && PlJson.Time(item, "modified") is { } modified)
                {
                    texts[id] = new PlText(id, modified, PlJson.Str(item, "content") ?? "", _time.GetUtcNow());
                }
            }

            await Bounded.ForEachAsync(chunk, 4, ct, async (d, t) =>
            {
                if (texts.TryGetValue(d.Id, out var text))
                {
                    await SizesAsync(d, text, t).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task<PlDetails> SizesAsync(PlDocument document, PlText text, CancellationToken ct)
    {
        var original = await _api.LengthAsync($"documents/{document.Id}/download/?original=true", ct).ConfigureAwait(false);
        var archive = document.HasArchive ? await _api.LengthAsync($"documents/{document.Id}/download/", ct).ConfigureAwait(false) : null;
        if (original is null || (document.HasArchive && archive is null))
        {
            // no length in the HEAD answers: the metadata says, at the cost of the server opening the files to read it
            using var metadata = await _api.GetJsonAsync($"documents/{document.Id}/metadata/", ct).ConfigureAwait(false);
            original ??= PlJson.Long(metadata.RootElement, "original_size");
            if (document.HasArchive)
            {
                archive ??= PlJson.Long(metadata.RootElement, "archive_size");
            }
        }

        if (original is null)
        {
            throw VfsException.Unavailable($"{_api.Server.Host} gives no size for document {document.Id}'s original file");
        }

        var bytes = Encoding.UTF8.GetByteCount(text.Content);
        var details = new PlDetails(text.Modified > document.Modified ? text.Modified : document.Modified, original.Value, archive, bytes, text.Content.EndsWith('\n'));
        _details[document.Id] = details;
        _dirty = true;
        return details;
    }

    /// <summary>
    /// A document's text as it is now: from what was read less than <paramref name="maxAge"/> ago (and of its version or
    /// later), else asked for. With no age given, anything read of its version will do (for sizes, which follow the version).
    /// </summary>
    public async Task<PlText> TextAsync(PlDocument document, CancellationToken ct, TimeSpan? maxAge = null)
    {
        if (_texts.Get(document.Id) is { } kept && kept.Modified >= document.Modified && (maxAge is not { } age || _time.GetUtcNow() - kept.ReadAt < age))
        {
            return kept;
        }

        using var doc = await _api.GetJsonAsync($"documents/{document.Id}/?fields=id,modified,content", ct).ConfigureAwait(false);
        var text = new PlText(document.Id, PlJson.Time(doc.RootElement, "modified") ?? document.Modified, PlJson.Str(doc.RootElement, "content") ?? "", _time.GetUtcNow());
        _texts.Put(text);
        return text;
    }

    /// <summary>Lets a text go, so the next open reads it again.</summary>
    public void ForgetText(long id) => _texts.Remove(id);

    /// <summary>Puts a document's details aside: it was not found when opened (deleted since the catalog was read).</summary>
    public void Forget(long id)
    {
        _details.TryRemove(id, out _);
        _texts.Remove(id);
    }

    /// <summary>Reads back what <see cref="Save"/> wrote, where it was written for <paramref name="key"/>.</summary>
    public bool Load(string file, string key)
    {
        try
        {
            if (!File.Exists(file))
            {
                return false;
            }

            using var stream = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
            if (PlState.Read(stream, key) is not var (catalog, saved))
            {
                _logger.LogInformation("paperless: the saved index was for other settings or another account; it is read afresh");
                return false;
            }

            foreach (var (id, details) in saved)
            {
                _details[id] = details;
            }

            Volatile.Write(ref _catalog, catalog);
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogWarning(ex, "paperless: the saved index could not be read; it is read afresh");
            return false;
        }
    }

    /// <summary>Writes the catalog and the details, where anything changed since the last write: beside, then over.</summary>
    public void Save(string file, string key)
    {
        if (!_dirty || Current is not { } catalog)
        {
            return;
        }

        _dirty = false;
        var details = new Dictionary<long, PlDetails>(_details);
        var temporary = file + ".new";
        try
        {
            using (var stream = new GZipStream(File.Create(temporary), CompressionLevel.Fastest))
            {
                PlState.Write(stream, key, catalog, details);
            }

            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dirty = true;
            _logger.LogWarning(ex, "paperless: the index could not be saved to {File}", file);
        }
    }

    /// <summary>The last few texts read, up to a total size, the least recently used let go first.</summary>
    private sealed class TextCache(long maxBytes)
    {
        private readonly LinkedList<PlText> _order = new();
        private readonly Dictionary<long, LinkedListNode<PlText>> _byId = new();
        private long _bytes;

        public PlText? Get(long id)
        {
            lock (_order)
            {
                if (!_byId.TryGetValue(id, out var node))
                {
                    return null;
                }

                _order.Remove(node);
                _order.AddFirst(node);
                return node.Value;
            }
        }

        public void Put(PlText text)
        {
            lock (_order)
            {
                RemoveLocked(text.Id);
                _byId[text.Id] = _order.AddFirst(text);
                _bytes += text.Content.Length * 2L;
                while (_bytes > maxBytes && _order.Last is { } last && last != _order.First)
                {
                    RemoveLocked(last.Value.Id);
                }
            }
        }

        public void Remove(long id)
        {
            lock (_order)
            {
                RemoveLocked(id);
            }
        }

        private void RemoveLocked(long id)
        {
            if (_byId.Remove(id, out var node))
            {
                _order.Remove(node);
                _bytes -= node.Value.Content.Length * 2L;
            }
        }
    }
}

/// <summary>A document's text as read, with the version it was read at.</summary>
internal sealed record PlText(long Id, DateTimeOffset Modified, string Content, DateTimeOffset ReadAt);
