using System.Text;
using System.Text.Json;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AnyFS.Sources.Paperless.Tests;

/// <summary>
/// Against a real server, only when one is named, and only reading (GET and HEAD, which the source enforces and these
/// tests check):
/// <code>
/// PAPERLESS_LIVE_URL=https://paperless.example.com PAPERLESS_LIVE_TOKEN_FILE=~/.config/anyfs-paperless/token \
///   dotnet test --filter PaperlessLiveTests
/// </code>
/// The token comes from <c>PAPERLESS_LIVE_TOKEN</c>, or from the file <c>PAPERLESS_LIVE_TOKEN_FILE</c> names: the token
/// alone, or an env file of <c>KEY=value</c> lines whose <c>PAPERLESS_API_TOKEN</c> (or the key
/// <c>PAPERLESS_LIVE_TOKEN_KEY</c> names) is used. It is never written anywhere or logged. Nothing here depends on what the
/// server holds: the checks are of the tree's shape against the API's own answers, on a sample of documents (the newest
/// ten and fifteen more chosen by a seed that is logged; <c>PAPERLESS_LIVE_SEED</c> repeats one). With
/// <c>PAPERLESS_LIVE_EXPORT=dir</c> the sample's files are copied there to be looked at; with
/// <c>PAPERLESS_LIVE_RECORD=dir</c> a few raw API answers are saved there, for fixtures' shapes (keep it out of git:
/// <c>tests/recordings/</c> is ignored).
/// </summary>
[TestClass]
public sealed class PaperlessLiveTests
{
    public TestContext TestContext { get; set; } = null!;

    private static (Uri Url, string Token)? Server()
    {
        var url = Environment.GetEnvironmentVariable("PAPERLESS_LIVE_URL");
        if (string.IsNullOrWhiteSpace(url) || PaperlessSettings.Tidy(url) is not { } tidied)
        {
            return null;
        }

        var token = Environment.GetEnvironmentVariable("PAPERLESS_LIVE_TOKEN");
        if (string.IsNullOrWhiteSpace(token) && Environment.GetEnvironmentVariable("PAPERLESS_LIVE_TOKEN_FILE") is { Length: > 0 } file)
        {
            var path = file.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), file[2..]) : file;
            var text = File.ReadAllText(path);
            var key = Environment.GetEnvironmentVariable("PAPERLESS_LIVE_TOKEN_KEY") is { Length: > 0 } k ? k : "PAPERLESS_API_TOKEN";
            var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal));
            token = line is not null ? line[(key.Length + 1)..].Trim().Trim('"', '\'') : text.Contains('=') ? null : text.Trim();
        }

        return string.IsNullOrWhiteSpace(token) ? null : (tidied, token);
    }

    [TestMethod]
    [Timeout(1_800_000, CooperativeCancellation = true)]
    public async Task TheTreeAgreesWithTheApiOnASample()
    {
        if (Server() is not var (url, token))
        {
            Assert.Inconclusive("PAPERLESS_LIVE_URL and a token (PAPERLESS_LIVE_TOKEN or PAPERLESS_LIVE_TOKEN_FILE) name no server");
            return;
        }

        var ct = TestContext.CancellationToken;
        var export = Environment.GetEnvironmentVariable("PAPERLESS_LIVE_EXPORT");
        await using var source = new PaperlessSource(new PaperlessSettings { Address = url.AbsoluteUri, ApiToken = token, Concurrency = 4 });
        using var context = new TestSourceContext("live");
        var started = DateTime.UtcNow;
        await source.InitialiseAsync(context, ct);
        TestContext.WriteLine($"started in {(DateTime.UtcNow - started).TotalSeconds:F1} s, {context.UpstreamRequests.Requests.Count} requests");

        var root = await Names(source, "", ct);
        CollectionAssert.Contains(root, "Paperless.md");
        CollectionAssert.Contains(root, "All");
        TestContext.WriteLine(Encoding.UTF8.GetString(await Read(source, "Paperless.md", ct)));

        // every document once under All/, as many as the API counts
        using var api = new PlApi(url, token, PlApi.CreateHandler(false, context.UpstreamWatcher), 2);
        var count = await api.CountAsync("documents/", "fields=id", ct);
        var all = new List<string>();
        foreach (var year in await Names(source, "All", ct))
        {
            all.AddRange((await Names(source, $"All/{year}", ct)).Select(n => $"All/{year}/{n}"));
        }

        Assert.AreEqual(count, all.Count, "document folders under All/ against the API's count");
        Assert.AreEqual(all.Count, all.Select(PathId).Distinct().Count(), "a document twice under All/");

        // the sample: the newest ten, and fifteen more by a seed
        using var newest = await api.GetJsonAsync("documents/?ordering=-modified&fields=id&page_size=10", ct);
        var newestIds = PlJson.Arr(newest.RootElement, "results").Select(e => PlJson.Long(e, "id")).OfType<long>().ToList();
        var seed = int.TryParse(Environment.GetEnvironmentVariable("PAPERLESS_LIVE_SEED"), out var s) ? s : Random.Shared.Next();
        TestContext.WriteLine($"seed {seed}");
        var random = new Random(seed);
        var sample = all.Where(p => newestIds.Contains(PathId(p))).Concat(all.OrderBy(_ => random.Next()).Take(15)).Distinct().ToList();

        var problems = new List<string>();
        foreach (var folder in sample)
        {
            var id = PathId(folder);
            var entries = await List(source, folder, ct);
            foreach (var e in entries)
            {
                var bytes = await Read(source, $"{folder}/{e.Name}", ct);
                if (bytes.LongLength != e.Length)
                {
                    problems.Add($"{folder}/{e.Name}: listed {e.Length}, read {bytes.LongLength}");
                }

                if (export is { Length: > 0 })
                {
                    var target = Path.Combine(export, folder.Replace('/', Path.DirectorySeparatorChar), e.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await File.WriteAllBytesAsync(target, bytes, ct);
                }
            }

            using var doc = await api.GetJsonAsync($"documents/{id}/?fields=id,content,tags,correspondent,document_type", ct);
            if (entries.Any(e => e.Name == PlDocuments.TextFile)
                && Encoding.UTF8.GetString(await Read(source, $"{folder}/{PlDocuments.TextFile}", ct)) != (PlJson.Str(doc.RootElement, "content") ?? ""))
            {
                problems.Add($"{folder}/content.txt is not the API's content");
            }

            var md = Encoding.UTF8.GetString(await Read(source, $"{folder}/{PlDocuments.MarkdownFile}", ct));
            if (!md.StartsWith(PlDocuments.WebAddress(url, id).AbsoluteUri + "\n\n# ", StringComparison.Ordinal))
            {
                problems.Add($"{folder}/document.md does not start with its address and title");
            }

            // under each of its tags', its correspondent's and its type's folders, by the same name
            var name = VfsPath.Name(folder);
            var catalog = source.Index.Current!;
            var d = catalog.Documents[id];
            var elsewhere = new List<string>();
            if (d.Correspondent is { } c && catalog.Correspondents.ContainsKey(c))
            {
                elsewhere.Add(await FolderOf(source, PlDocuments.ByCorrespondentFolder, c, ct));
            }

            if (d.DocumentType is { } t && catalog.DocumentTypes.ContainsKey(t))
            {
                elsewhere.Add(await FolderOf(source, PlDocuments.ByDocumentTypeFolder, t, ct));
            }

            foreach (var tag in d.Tags.Where(catalog.Tags.ContainsKey))
            {
                elsewhere.Add(await TagFolder(source, catalog, tag, ct));
            }

            foreach (var at in elsewhere)
            {
                if (!(await Names(source, at, ct)).Contains(name))
                {
                    problems.Add($"{name} is not in {at}");
                }
            }
        }

        // a walk after the first asks nothing per document where nothing changed (another person's edit meanwhile allowed for)
        await source.WalkAsync(ct);
        var before = context.UpstreamRequests.Requests.Count;
        await source.WalkAsync(ct);
        var walk = context.UpstreamRequests.Requests.Skip(before).ToList();
        var perDocument = walk.Count(r => r.Target.Contains("/download/", StringComparison.Ordinal) || r.Target.Contains("content", StringComparison.Ordinal));
        TestContext.WriteLine($"a quiet walk: {walk.Count} requests, {perDocument} per document");
        Assert.IsTrue(perDocument <= 6, string.Join("\n", walk.Select(r => r.ToString())));

        var requests = context.UpstreamRequests.Requests;
        TestContext.WriteLine($"{sample.Count} documents checked; {requests.Count} requests in all in {(DateTime.UtcNow - started).TotalSeconds:F1} s");
        Assert.IsTrue(requests.All(r => r.What is "GET" or "HEAD"), "only reads: " + string.Join("\n", requests.Where(r => r.What is not ("GET" or "HEAD"))));
        foreach (var p in problems)
        {
            TestContext.WriteLine(p);
        }

        Assert.AreEqual(0, problems.Count, "problems with the sample (above)");
    }

    /// <summary>Saves a few raw answers, for the fixtures' shapes, to <c>PAPERLESS_LIVE_RECORD</c>: GETs only, a page or two each.</summary>
    [TestMethod]
    public async Task RecordAnswers()
    {
        if (Server() is not var (url, token) || Environment.GetEnvironmentVariable("PAPERLESS_LIVE_RECORD") is not { Length: > 0 } folder)
        {
            Assert.Inconclusive("PAPERLESS_LIVE_RECORD, PAPERLESS_LIVE_URL and a token name nowhere to record and nothing to record from");
            return;
        }

        var ct = TestContext.CancellationToken;
        Directory.CreateDirectory(folder);
        using var api = new PlApi(url, token, PlApi.CreateHandler(false, null), 2);
        foreach (var (file, relative) in new[]
        {
            ("documents.json", $"documents/?ordering=-modified&page_size=3&fields={PlDocument.Fields}"),
            ("document-content.json", "documents/?ordering=-modified&page_size=1&fields=id,modified,content"),
            ("tags.json", "tags/?page_size=10"),
            ("correspondents.json", "correspondents/?page_size=5"),
            ("document_types.json", "document_types/?page_size=5"),
            ("storage_paths.json", "storage_paths/?page_size=5"),
            ("custom_fields.json", "custom_fields/?page_size=20"),
            ("saved_views.json", "saved_views/?page_size=20"),
            ("ids.json", "documents/?ordering=id&fields=id&page_size=5"),
        })
        {
            try
            {
                using var doc = await api.GetJsonAsync(relative, ct);
                await File.WriteAllTextAsync(Path.Combine(folder, file), JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true }), ct);
            }
            catch (VfsException ex)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, file + ".error.txt"), ex.Message, ct);
            }
        }

        // what a HEAD of a download says: whether the length comes through
        using var first = await api.GetJsonAsync("documents/?ordering=-modified&page_size=1&fields=id,archived_file_name", ct);
        if (PlJson.Arr(first.RootElement, "results").FirstOrDefault() is { ValueKind: JsonValueKind.Object } d && PlJson.Long(d, "id") is { } id)
        {
            var original = await api.LengthAsync($"documents/{id}/download/?original=true", ct);
            var archive = PlJson.Str(d, "archived_file_name") is null ? null : await api.LengthAsync($"documents/{id}/download/", ct);
            await File.WriteAllTextAsync(Path.Combine(folder, "head.txt"), $"original length: {original?.ToString() ?? "none"}\narchive length: {archive?.ToString() ?? "none or no archive"}\napi {api.Version}, server {api.ServerApiVersion}, release {api.ServerVersion}\n", ct);
        }
    }

    private static long PathId(string path) => PlDocuments.IdOf(VfsPath.Name(path)) ?? -1;

    /// <summary>A correspondent's or type's folder, by its id, as the tree names it.</summary>
    private static Task<string> FolderOf(ISource source, string way, long id, CancellationToken ct)
    {
        _ = ct;
        var tree = PlTree.Build(((PaperlessSource)source).Index.Current!, new PaperlessSettings());
        return Task.FromResult($"{way}/{tree.Folder(way)!.Children.Single(c => c.Id == id).Name}");
    }

    private static Task<string> TagFolder(ISource source, PlCatalog catalog, long tag, CancellationToken ct)
    {
        _ = (source, ct);
        var tree = PlTree.Build(catalog, new PaperlessSettings());
        var parents = PlDocuments.Parents(catalog);
        var chain = new List<long>();
        for (long? at = tag; at is { } current && !chain.Contains(current); at = parents[current])
        {
            chain.Insert(0, current);
        }

        var path = PlDocuments.ByTagFolder;
        foreach (var t in chain)
        {
            path += "/" + tree.Folder(path)!.Children.Single(c => c.Kind == PlKind.Folder && c.Id == t).Name;
        }

        return Task.FromResult(path);
    }

    private static async Task<List<VfsEntry>> List(ISource source, string path, CancellationToken ct)
    {
        var list = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, ct))
        {
            list.Add(e);
        }

        return list;
    }

    private static async Task<List<string>> Names(ISource source, string path, CancellationToken ct) => (await List(source, path, ct)).Select(e => e.Name).ToList();

    private static async Task<byte[]> Read(ISource source, string path, CancellationToken ct)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, ct);
        var buffer = new byte[file.Length];
        var read = await file.ReadFullyAsync(0, buffer, ct);
        return buffer[..read];
    }
}
