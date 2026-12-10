using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace AnyFS.Sources.Paperless.Tests;

/// <summary>A document the fake holds: what the list gives, its text and its files.</summary>
internal sealed class FakeDocument
{
    public long Id { get; set; }

    public string Title { get; set; } = "";

    public string Created { get; set; } = "2026-03-14";

    public DateTimeOffset Modified { get; set; } = new(2026, 3, 15, 9, 0, 0, TimeSpan.Zero);

    public DateTimeOffset Added { get; set; } = new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero);

    public long? Correspondent { get; set; }

    public long? DocumentType { get; set; }

    public long? StoragePath { get; set; }

    public List<long> Tags { get; set; } = [];

    public long? Asn { get; set; }

    public string? OriginalFileName { get; set; } = "scan.pdf";

    public string MimeType { get; set; } = "application/pdf";

    public int? PageCount { get; set; } = 1;

    public List<object> CustomFields { get; set; } = [];

    public List<object> Notes { get; set; } = [];

    public int Versions { get; set; } = 1;

    public string Content { get; set; } = "";

    public byte[] Original { get; set; } = Encoding.ASCII.GetBytes("%PDF-1.4 original");

    /// <summary>The archive's bytes; null where Paperless made none.</summary>
    public byte[]? Archive { get; set; }

    public Dictionary<string, object?> Json(int version) => new()
    {
        ["id"] = Id,
        ["title"] = Title,
        ["content"] = Content,
        // API 9 and later: a date; before, a datetime
        ["created"] = version >= 9 ? Created : Created + "T00:00:00+10:00",
        ["modified"] = Modified.ToString("o", CultureInfo.InvariantCulture),
        ["added"] = Added.ToString("o", CultureInfo.InvariantCulture),
        ["correspondent"] = Correspondent,
        ["document_type"] = DocumentType,
        ["storage_path"] = StoragePath,
        ["tags"] = Tags,
        ["archive_serial_number"] = Asn,
        ["original_file_name"] = OriginalFileName,
        ["archived_file_name"] = Archive is null ? null : Path.ChangeExtension(OriginalFileName ?? "archive", ".pdf"),
        ["mime_type"] = MimeType,
        ["page_count"] = PageCount,
        ["custom_fields"] = CustomFields,
        ["notes"] = Notes,
        ["versions"] = Enumerable.Range(0, Versions).Select(i => new { id = Id * 100 + i, added = Added, is_root = i == 0 }).ToList(),
        ["owner"] = 1,
        ["user_can_change"] = true,
    };
}

/// <summary>
/// A Paperless-ngx server in memory, answering its REST API in the shape of API 10 (the shape recorded from the library
/// instance): lists paged with <c>count</c>, <c>next</c> and <c>results</c>; <c>fields=</c>; the filters the source and the
/// tests' saved views use; HEAD and GET downloads; the metadata endpoint; the API version asked for in <c>Accept</c> (406
/// for one it has not). Switches for a refused token, endpoints refused, a sign-in page in front of it, answers that ask
/// for a wait, and HEAD answers without a length. Every request is recorded.
/// </summary>
internal sealed class FakePaperless : HttpMessageHandler
{
    public const string Server = "https://paperless.example.test/";

    public List<FakeDocument> Documents { get; } = [];

    public List<object> Tags { get; } = [];

    public List<object> Correspondents { get; } = [];

    public List<object> DocumentTypes { get; } = [];

    public List<object> StoragePaths { get; } = [];

    public List<object> CustomFields { get; } = [];

    public List<object> SavedViews { get; } = [];

    public int NewestVersion { get; set; } = 10;

    public int OldestVersion { get; set; } = 9;

    /// <summary>Paperless's own largest page.</summary>
    public int LargestPage { get; set; } = 100_000;

    public bool RefuseToken { get; set; }

    /// <summary>A sign-in page in front of the API (an SSO proxy): every answer is HTML.</summary>
    public bool SignInPage { get; set; }

    /// <summary>Routes (<c>saved_views/</c>) the account may not read.</summary>
    public HashSet<string> Forbidden { get; } = new(StringComparer.Ordinal);

    /// <summary>Statuses to answer the next requests with (429 and 503 with <c>Retry-After: 0</c>).</summary>
    public ConcurrentQueue<HttpStatusCode> Next { get; } = new();

    /// <summary>HEAD answers without a length (a proxy that compresses).</summary>
    public bool NoHeadLength { get; set; }

    /// <summary>Full-text queries fail (a damaged search index).</summary>
    public bool QueryFails { get; set; }

    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>The requests made since the log was last cleared, as <c>GET documents/?…</c> (the server's address and <c>/api/</c> left out).</summary>
    public List<string> Log => [.. Requests];

    public static object Named(long id, string name, long? parent = null) => new { id, name, slug = name.ToLowerInvariant(), parent, document_count = 0, user_can_change = true };

    public FakeDocument Add(long id, string title, string created = "2026-03-14", string content = "Some text.\n", Action<FakeDocument>? configure = null)
    {
        var d = new FakeDocument { Id = id, Title = title, Created = created, Content = content };
        configure?.Invoke(d);
        Documents.Add(d);
        return d;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var uri = request.RequestUri!;
        var relative = uri.AbsoluteUri.StartsWith(Server + "api/", StringComparison.Ordinal) ? uri.AbsoluteUri[(Server.Length + 4)..] : uri.AbsoluteUri;
        Requests.Enqueue($"{request.Method} {relative}");

        if (SignInPage)
        {
            return Html("<html><body>Sign in</body></html>");
        }

        if (Next.TryDequeue(out var status))
        {
            var waited = new HttpResponseMessage(status) { Content = new StringContent("{\"detail\":\"slow down\"}", Encoding.UTF8, "application/json") };
            waited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return waited;
        }

        if (request.Headers.Authorization is not { Scheme: "Token", Parameter: "secret-token" } || RefuseToken)
        {
            return Json(HttpStatusCode.Unauthorized, new { detail = "Invalid token." });
        }

        var version = NewestVersion;
        foreach (var accept in request.Headers.Accept)
        {
            if (accept.MediaType == "application/json" && accept.Parameters.FirstOrDefault(p => p.Name == "version") is { Value: { } v })
            {
                version = int.Parse(v, CultureInfo.InvariantCulture);
            }
        }

        if (version > NewestVersion || version < OldestVersion)
        {
            return Versioned(Json(HttpStatusCode.NotAcceptable, new { detail = "Invalid version in \"Accept\" header." }));
        }

        var path = uri.AbsolutePath[(new Uri(Server).AbsolutePath.Length + 4)..];
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (Forbidden.Any(path.StartsWith))
        {
            return Versioned(Json(HttpStatusCode.Forbidden, new { detail = "You do not have permission to perform this action." }));
        }

        return Versioned(path switch
        {
            "documents/" => DocumentList(query, version),
            "profile/" => Json(HttpStatusCode.OK, new { username = "reader", first_name = "Rea", last_name = "Der" }),
            "tags/" => Page(Tags, query),
            "correspondents/" => Page(Correspondents, query),
            "document_types/" => Page(DocumentTypes, query),
            "storage_paths/" => Page(StoragePaths, query),
            "custom_fields/" => Page(CustomFields, query),
            "saved_views/" => Page(SavedViews, query),
            _ when path.StartsWith("documents/", StringComparison.Ordinal) => DocumentRoute(request.Method, path, query, version),
            _ => Json(HttpStatusCode.NotFound, new { detail = "Not found." }),
        });

        HttpResponseMessage Versioned(HttpResponseMessage response)
        {
            response.Headers.Add("X-Api-Version", NewestVersion.ToString(CultureInfo.InvariantCulture));
            response.Headers.Add("X-Version", "2.99.0-test");
            return response;
        }
    }

    private HttpResponseMessage DocumentRoute(HttpMethod method, string path, System.Collections.Specialized.NameValueCollection query, int version)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !long.TryParse(parts[1], out var id) || Documents.FirstOrDefault(d => d.Id == id) is not { } d)
        {
            return Json(HttpStatusCode.NotFound, new { detail = "No Document matches the given query." });
        }

        switch (parts.Length == 2 ? "" : parts[2])
        {
            case "":
                return Json(HttpStatusCode.OK, Pick(d.Json(version), query["fields"]));
            case "download":
                var archive = query["original"] != "true" && d.Archive is not null;
                var bytes = archive ? d.Archive! : d.Original;
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(method == HttpMethod.Head ? [] : bytes) };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(archive ? "application/pdf" : d.MimeType);
                response.Content.Headers.ContentLength = method == HttpMethod.Head && NoHeadLength ? null : bytes.Length;
                return response;
            case "metadata":
                return Json(HttpStatusCode.OK, new { original_size = d.Original.Length, archive_size = d.Archive?.Length, has_archive_version = d.Archive is not null, original_filename = d.OriginalFileName });
            default:
                return Json(HttpStatusCode.NotFound, new { detail = "Not found." });
        }
    }

    private HttpResponseMessage DocumentList(System.Collections.Specialized.NameValueCollection query, int version)
    {
        IEnumerable<FakeDocument> docs = Documents;
        foreach (var key in query.AllKeys.OfType<string>())
        {
            var value = query[key]!;
            var ids = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => long.TryParse(s, out var n) ? n : -1).ToList();
            docs = key switch
            {
                "modified__gt" => docs.Where(d => d.Modified > DateTimeOffset.Parse(value, CultureInfo.InvariantCulture)).ToList(),
                "id__in" => docs.Where(d => ids.Contains(d.Id)).ToList(),
                "tags__id__all" => docs.Where(d => ids.All(d.Tags.Contains)).ToList(),
                "tags__id__in" => docs.Where(d => ids.Any(d.Tags.Contains)).ToList(),
                "tags__id__none" => docs.Where(d => !ids.Any(d.Tags.Contains)).ToList(),
                "is_tagged" => docs.Where(d => d.Tags.Count > 0 == (value is "1" or "true")).ToList(),
                "correspondent__id" => docs.Where(d => d.Correspondent == ids[0]).ToList(),
                "correspondent__isnull" => docs.Where(d => d.Correspondent is null == (value is "1" or "true")).ToList(),
                "title__icontains" => docs.Where(d => d.Title.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList(),
                "query" when QueryFails => throw new BadQuery(),
                "query" => docs.Where(d => d.Content.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList(),
                "ordering" or "fields" or "page" or "page_size" => docs,
                _ => throw new InvalidOperationException($"the fake does not filter by {key}"),
            };
        }

        docs = query["ordering"] switch
        {
            "-modified" => docs.OrderByDescending(d => d.Modified),
            _ => docs.OrderBy(d => d.Id),
        };
        return Page(docs.Select(d => (object)Pick(d.Json(version), query["fields"])).ToList(), query);
    }

    private HttpResponseMessage Page(List<object> all, System.Collections.Specialized.NameValueCollection query)
    {
        var size = Math.Min(int.TryParse(query["page_size"], out var s) ? s : 25, LargestPage);
        var page = int.TryParse(query["page"], out var p) ? p : 1;
        if (page > 1 && (page - 1) * size >= all.Count)
        {
            return Json(HttpStatusCode.NotFound, new { detail = "Invalid page." });
        }

        var results = all.Skip((page - 1) * size).Take(size).ToList();
        var next = page * size < all.Count ? $"{Server}api/next?page={page + 1}" : null;
        return Json(HttpStatusCode.OK, new { count = all.Count, next, previous = (string?)null, results });
    }

    private static Dictionary<string, object?> Pick(Dictionary<string, object?> json, string? fields)
    {
        if (string.IsNullOrEmpty(fields))
        {
            return json;
        }

        var wanted = fields.Split(',').ToHashSet(StringComparer.Ordinal);
        return json.Where(kv => wanted.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body)
        => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Html(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private sealed class BadQuery : Exception;

    /// <summary>Wraps the fake so a query it cannot run answers 400, as Paperless does for a broken full-text query.</summary>
    public HttpMessageHandler Handler() => new BadQueryAs400(this);

    private sealed class BadQueryAs400(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            catch (BadQuery)
            {
                return Json(HttpStatusCode.BadRequest, new { detail = "Invalid more_like or query" });
            }
        }
    }
}
