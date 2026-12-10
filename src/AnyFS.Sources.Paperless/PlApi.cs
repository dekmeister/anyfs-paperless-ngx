using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AnyFS.Sdk;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// Paperless-ngx's REST API, read with an API token (<c>Authorization: Token …</c>). Every request names the API version
/// it is written for (<c>Accept: application/json; version=10</c>); a server that answers 406 for it is asked again in
/// the newest it says it has, down to <see cref="OldestVersion"/>. Lists are read a page at a time, the pages after the
/// first a few at once. Only GET and HEAD are ever sent: <see cref="ReadOnlyHandler"/> refuses anything else before it
/// leaves the process.
/// </summary>
internal sealed class PlApi : IDisposable
{
    /// <summary>The API version the source is written and tested against.</summary>
    public const int NewestVersion = 10;

    /// <summary>The oldest it reads: 9 made <c>created</c> a date; Paperless itself supports 9 and 10.</summary>
    public const int OldestVersion = 9;

    /// <summary>Paperless's largest page.</summary>
    public const int LargestPage = 100_000;

    private const int Retries = 3;
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(2);

    private readonly Uri _server;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private int _version = NewestVersion;

    public PlApi(Uri server, string token, HttpMessageHandler handler, int requestsAtOnce, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _server = server;
        _gate = new SemaphoreSlim(Math.Max(1, requestsAtOnce));
        _delay = delay ?? Task.Delay;
        _http = new HttpClient(new ReadOnlyHandler(handler), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(100) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AnyFS-Paperless/0.1");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Token", token);
    }

    /// <summary>The server's address, with a slash at the end.</summary>
    public Uri Server => _server;

    /// <summary>The API version asked for: <see cref="NewestVersion"/>, or lower once a server refused it.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>The newest API version the server says it has (<c>X-Api-Version</c>), once it has said.</summary>
    public int? ServerApiVersion { get; private set; }

    /// <summary>The Paperless-ngx release the server says it is (<c>X-Version</c>), once it has said.</summary>
    public string? ServerVersion { get; private set; }

    /// <summary>
    /// The handler a source sends through: decompressing, any certificate taken where asked, and the host's watcher told of
    /// each request (the Operations tab), just above the sockets as docs/plugin-authoring.md asks.
    /// </summary>
    public static HttpMessageHandler CreateHandler(bool trustAnyCertificate, IUpstreamWatcher? watcher)
    {
        // HttpClientHandler, not SocketsHttpHandler: the latter's certificate options are in System.Net.Security, which the
        // trimmed host does not carry (anyfs plugin check)
        var inner = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 16,
            AllowAutoRedirect = false,
        };
        if (trustAnyCertificate)
        {
            inner.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        return UpstreamRequestsHandler.Around(inner, watcher);
    }

    /// <summary>The address of <paramref name="relative"/> (<c>documents/?page_size=1</c>) under the server's <c>/api/</c>.</summary>
    public Uri Address(string relative) => new(_server, "api/" + relative.TrimStart('/'));

    /// <summary>A JSON answer to a GET of <paramref name="relative"/>.</summary>
    public async Task<JsonDocument> GetJsonAsync(string relative, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, Address(relative), ct).ConfigureAwait(false);
        return await ReadJsonAsync(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Every item a list endpoint gives for <paramref name="query"/> (escaped already, without <c>page</c> or
    /// <c>page_size</c>), <paramref name="pageSize"/> a request, each item cloned out of its page. The first page says how
    /// many there are; the rest are asked for at once (as many as the gate lets through).
    /// </summary>
    public async Task<List<JsonElement>> ListAllAsync(string route, string query, int pageSize, CancellationToken ct)
    {
        var (first, count) = await PageAsync(route, query, pageSize, 1, ct).ConfigureAwait(false);
        // a server whose pages are smaller than asked for (its own largest) is paged by the size it gave
        var size = first.Count > 0 && first.Count < pageSize ? first.Count : pageSize;
        var pages = count is { } n && n > first.Count ? (int)Math.Min((n + size - 1) / size, int.MaxValue) : 1;
        var results = new List<JsonElement>[pages];
        results[0] = first;
        if (pages > 1)
        {
            await Bounded.ForEachAsync(Enumerable.Range(2, pages - 1), 4, ct, async (page, t) =>
            {
                results[page - 1] = (await PageAsync(route, query, pageSize, page, t).ConfigureAwait(false)).Items;
            }).ConfigureAwait(false);
        }

        return results.Where(r => r is not null).SelectMany(r => r).ToList();
    }

    /// <summary>How many items a list endpoint has for <paramref name="query"/>: one item asked for.</summary>
    public async Task<long> CountAsync(string route, string query, CancellationToken ct)
        => (await PageAsync(route, query, 1, 1, ct).ConfigureAwait(false)).Count ?? 0;

    /// <summary>The length a HEAD request of <paramref name="relative"/> says, or null where it says none.</summary>
    public async Task<long?> LengthAsync(string relative, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Head, Address(relative), ct).ConfigureAwait(false);
        return response.Content.Headers.ContentLength;
    }

    /// <summary>Opens <paramref name="relative"/> to be read through; the stream disposes the response with it.</summary>
    public async Task<Stream> OpenAsync(string relative, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, Address(relative), ct).ConfigureAwait(false);
        try
        {
            return new ResponseOwningStream(response, await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }

    private async Task<(List<JsonElement> Items, long? Count)> PageAsync(string route, string query, int pageSize, int page, CancellationToken ct)
    {
        var relative = $"{route}?{(query.Length == 0 ? "" : query + "&")}page_size={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            using var doc = await GetJsonAsync(relative, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var items = PlJson.Arr(root, "results").Select(e => e.Clone()).ToList();
            return (items, PlJson.Long(root, "count"));
        }
        catch (VfsException ex) when (page > 1 && ex.Error == VfsError.NotFound)
        {
            // the list shrank as its pages were read: what is past its end is nothing ("Invalid page.")
            return ([], null);
        }
    }

    /// <summary>
    /// Sends a request and gives back a successful answer: a 406 for the version asked for steps down a version; a 429 or
    /// 503 waits as the server asks and tries again; anything else that is no success is thrown as a <see cref="VfsException"/>.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri address, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var version = Version;
            HttpResponseMessage response;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var request = new HttpRequestMessage(method, address);
                request.Headers.Accept.ParseAdd($"application/json; version={version.ToString(CultureInfo.InvariantCulture)}");
                request.Headers.Accept.ParseAdd("*/*; q=0.1");
                if (method == HttpMethod.Head)
                {
                    // a compressed answer has no length to give: Caddy and others leave an unencoded one alone
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }

                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw VfsException.Unavailable($"{_server.Host}: {ex.Message}");
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw VfsException.Unavailable($"{_server.Host} did not answer in time ({ex.Message})");
            }
            finally
            {
                _gate.Release();
            }

            Remember(response);
            if (response.IsSuccessStatusCode)
            {
                if (method == HttpMethod.Get && IsHtml(response) && address.AbsolutePath.Contains("/api/", StringComparison.Ordinal) && !address.AbsolutePath.Contains("/download/", StringComparison.Ordinal))
                {
                    response.Dispose();
                    throw new VfsException(VfsError.AccessDenied, $"{_server.Host} answered with a web page, not Paperless's API: is a sign-in page (an SSO proxy) in front of it?");
                }

                return response;
            }

            var status = response.StatusCode;
            if (status == HttpStatusCode.NotAcceptable && version > OldestVersion)
            {
                // the version asked for is not the server's: its newest, where it says one, else the next down
                var next = ServerApiVersion is { } newest && newest < version && newest >= OldestVersion ? newest : version - 1;
                Interlocked.CompareExchange(ref _version, next, version);
                response.Dispose();
                continue;
            }

            if ((status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) && attempt < Retries)
            {
                var wait = RetryAfter(response) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
                response.Dispose();
                if (wait > LongestWait)
                {
                    throw VfsException.Unavailable($"{_server.Host} asks AnyFS to wait {wait.TotalSeconds:F0} seconds");
                }

                UpstreamPatience.ThrowIfOutlasted(wait, _server.Host);
                await _delay(wait, ct).ConfigureAwait(false);
                continue;
            }

            var message = await DetailAsync(response, ct).ConfigureAwait(false);
            response.Dispose();
            throw Failure(status, address, message, version);
        }
    }

    private void Remember(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Api-Version", out var api) && int.TryParse(api.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
        {
            ServerApiVersion = n;
        }

        if (response.Headers.TryGetValues("X-Version", out var release) && release.FirstOrDefault() is { Length: > 0 } v)
        {
            ServerVersion = v;
        }
    }

    private static bool IsHtml(HttpResponseMessage response)
        => response.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
        => response.Headers.RetryAfter is { } after
            ? after.Delta ?? (after.Date is { } date ? date - DateTimeOffset.UtcNow : null)
            : null;

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw VfsException.Unavailable($"{UpstreamRequestsHandler.Shown(response.RequestMessage?.RequestUri)} answered with what is not JSON ({ex.Message})");
        }
    }

    /// <summary>What a failed answer says of itself: Paperless's <c>detail</c>, or the start of its text.</summary>
    private static async Task<string?> DetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (text.Length == 0 || IsHtml(response))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.ValueKind switch
                {
                    JsonValueKind.Object => PlJson.Str(doc.RootElement, "detail") ?? Shorten(text),
                    JsonValueKind.Array => string.Join("; ", doc.RootElement.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())),
                    _ => Shorten(text),
                };
            }
            catch (JsonException)
            {
                return Shorten(text);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return null;
        }
    }

    private static string Shorten(string text) => SafeNames.Cut(SafeNames.OneLine(text), 200);

    private VfsException Failure(HttpStatusCode status, Uri address, string? message, int version)
    {
        var said = $"{UpstreamRequestsHandler.Shown(address)} answered {(int)status}{(message is { Length: > 0 } ? ": " + message : "")}";
        return status switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new VfsException(VfsError.NotFound, said),
            HttpStatusCode.Unauthorized => new VfsException(VfsError.AccessDenied, $"{_server.Host} refused the API token ({said})"),
            HttpStatusCode.Forbidden => new VfsException(VfsError.AccessDenied, said),
            HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
                => new VfsException(VfsError.AccessDenied, $"{_server.Host} sent AnyFS elsewhere ({said}, to {address}): is a sign-in page in front of the API?"),
            HttpStatusCode.NotAcceptable => new VfsException(VfsError.NotSupported, $"{_server.Host} has none of the API versions this plugin reads ({OldestVersion} to {NewestVersion}; asked for {version}): Paperless-ngx {ServerVersion ?? "there"} is older than it supports"),
            // a query the server will not take (a saved view's rule it does not know): nothing this source can mend by asking again
            HttpStatusCode.BadRequest => new VfsException(VfsError.NotSupported, said),
            _ => VfsException.Unavailable(said),
        };
    }

    /// <summary>Refuses every request but GET and HEAD before it is sent: the source reads, and nothing can make it write.</summary>
    internal sealed class ReadOnlyHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.Method == HttpMethod.Get || request.Method == HttpMethod.Head
                ? base.SendAsync(request, cancellationToken)
                : throw new InvalidOperationException($"The Paperless source only reads: a {request.Method} request to {UpstreamRequestsHandler.Shown(request.RequestUri)} was refused before it was sent.");
    }

    /// <summary>A response's body that disposes the response when it is disposed.</summary>
    private sealed class ResponseOwningStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
