using System.Net;
using System.Text;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AnyFS.Sources.Paperless.Tests;

/// <summary>A small server the tests share the shape of: nested tags, twin names, every custom field type, awkward titles.</summary>
internal static class Sample
{
    public const string Invoice = "All/2026/2026-03-14 Invoice March (10)";

    public static FakePaperless Server()
    {
        var p = new FakePaperless();
        p.Tags.Add(FakePaperless.Named(1, "Finance"));
        p.Tags.Add(FakePaperless.Named(2, "2026", parent: 1));
        p.Tags.Add(FakePaperless.Named(3, "inbox"));
        p.Tags.Add(FakePaperless.Named(4, "Electronics"));
        p.Tags.Add(FakePaperless.Named(5, "Datasheets", parent: 4));
        p.Tags.Add(FakePaperless.Named(6, "Regulators", parent: 5));
        p.Correspondents.Add(FakePaperless.Named(1, "Acme Pty Ltd"));
        p.Correspondents.Add(FakePaperless.Named(2, "ACME PTY LTD"));
        p.DocumentTypes.Add(FakePaperless.Named(1, "Invoice"));
        p.DocumentTypes.Add(FakePaperless.Named(2, "Datasheet"));
        p.StoragePaths.Add(new { id = 1, name = "Finance/Invoices", path = "{{ created_year }}/{{ title }}" });
        p.CustomFields.Add(new { id = 1, name = "Amount", data_type = "monetary", extra_data = new { default_currency = "AUD" } });
        p.CustomFields.Add(new { id = 2, name = "Paid", data_type = "boolean" });
        p.CustomFields.Add(new { id = 3, name = "Related", data_type = "documentlink" });
        p.CustomFields.Add(new { id = 4, name = "Due", data_type = "date" });
        p.CustomFields.Add(new { id = 5, name = "Kind", data_type = "select", extra_data = new { select_options = new[] { new { id = "opt1", label = "Utility" } } } });
        p.CustomFields.Add(new { id = 6, name = "Comment", data_type = "longtext" });
        p.SavedViews.Add(new { id = 1, name = "Finance", filter_rules = new[] { new { rule_type = 6, value = (string?)"1" } } });
        p.SavedViews.Add(new { id = 2, name = "From the future", filter_rules = new[] { new { rule_type = 99, value = (string?)"x" } } });
        p.SavedViews.Add(new { id = 3, name = "Acme, not inbox", filter_rules = new[] { new { rule_type = 3, value = (string?)"1" }, new { rule_type = 17, value = (string?)"3" } } });

        p.Add(10, "Invoice March", content: "Total due: 1,234.50\nThanks", configure: d =>
        {
            d.Correspondent = 1;
            d.DocumentType = 1;
            d.StoragePath = 1;
            d.Tags = [1, 2, 3];
            d.Asn = 431;
            d.PageCount = 3;
            d.Archive = Encoding.ASCII.GetBytes("%PDF-1.7 archived, a little longer");
            d.CustomFields =
            [
                new { field = 1, value = "AUD1234.5" },
                new { field = 2, value = true },
                new { field = 3, value = new[] { 12 } },
                new { field = 4, value = "2026-04-01" },
                new { field = 5, value = "opt1" },
                new { field = 6, value = "line one\nline two" },
            ];
            d.Notes = [new { id = 1, note = "Paid by card.", created = "2026-03-18T08:00:00Z", user = new { id = 1, username = "dek", first_name = "", last_name = "" } }];
        });
        p.Add(11, "Invoice March", configure: d => { d.Tags = [1]; d.Correspondent = 1; });
        p.Add(12, "LM317 datasheet", created: "2024-05-01", configure: d => { d.Tags = [4, 5, 6]; d.DocumentType = 2; d.OriginalFileName = "lm317.pdf"; });
        p.Add(13, new string('x', 150) + " and the rest of a very long title", created: "2025-01-01");
        p.Add(14, "a/b:c*?. ", created: "2025-02-02");
        p.Add(15, "CON", created: "2025-03-03");
        p.Add(16, "", created: "2025-04-04", configure: d => { d.OriginalFileName = "receipt.jpg"; d.MimeType = "image/jpeg"; });
        p.Add(17, "Weird original", created: "2025-05-05", configure: d => d.OriginalFileName = "archive.pdf");
        p.Add(18, "No extension", created: "2025-06-06", content: "", configure: d => { d.OriginalFileName = "README"; d.MimeType = "text/plain"; });
        return p;
    }

    public static async Task<(PaperlessSource Source, TestSourceContext Context)> OpenAsync(FakePaperless p, Action<PaperlessSettings>? configure = null, string? state = null)
    {
        var settings = new PaperlessSettings { Address = FakePaperless.Server, ApiToken = "secret-token" };
        configure?.Invoke(settings);
        var source = new PaperlessSource(settings, p.Handler, state ?? NewState(), TimeZoneInfo.Utc);
        var context = new TestSourceContext("paperless");
        await source.InitialiseAsync(context, CancellationToken.None);
        return (source, context);
    }

    public static string NewState() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "anyfs-paperless-tests", Guid.NewGuid().ToString("N"))).FullName;

    public static async Task<List<VfsEntry>> ListAsync(ISource source, string path)
    {
        var list = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            list.Add(e);
        }

        return list;
    }

    public static async Task<List<string>> NamesAsync(ISource source, string path) => (await ListAsync(source, path)).Select(e => e.Name).ToList();

    public static async Task<byte[]> ReadBytesAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        var read = await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return buffer[..read];
    }

    public static async Task<string> ReadAsync(ISource source, string path) => Encoding.UTF8.GetString(await ReadBytesAsync(source, path));
}

/// <summary>The SDK's contract, on a document's Markdown.</summary>
[TestClass]
public sealed class PaperlessMarkdownContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var file = Sample.Invoice + "/document.md";
        return new SourceContractSetup(source, Sample.Invoice, file, await Sample.ReadBytesAsync(source, file));
    }
}

/// <summary>The SDK's contract, on an original file read through the spool.</summary>
[TestClass]
public sealed class PaperlessOriginalContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var file = Sample.Invoice + "/scan.pdf";
        return new SourceContractSetup(source, Sample.Invoice, file, await Sample.ReadBytesAsync(source, file));
    }
}

[TestClass]
public sealed class PaperlessLayoutTests
{
    [TestMethod]
    public async Task TheRootHasTheInfoFileAndEveryWayIn()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        CollectionAssert.AreEquivalent(new[] { "Paperless.md", "All", "By tag", "By correspondent", "By document type", "Saved views" }, await Sample.NamesAsync(source, ""));
        CollectionAssert.AreEquivalent(new[] { "2026", "2025", "2024" }, await Sample.NamesAsync(source, "All"));
    }

    [TestMethod]
    public async Task EachWayInCanBeTurnedOff()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server(), s => { s.ByTag = false; s.ByCorrespondent = false; s.ByDocumentType = false; s.SavedViews = false; s.ArchiveVersion = false; s.Text = false; });
        CollectionAssert.AreEquivalent(new[] { "Paperless.md", "All" }, await Sample.NamesAsync(source, ""));
        CollectionAssert.AreEquivalent(new[] { "scan.pdf", "document.md" }, await Sample.NamesAsync(source, Sample.Invoice));
    }

    [TestMethod]
    public async Task ADocumentFolderHoldsItsFilesAndEachReadsAsListed()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        var entries = await Sample.ListAsync(source, Sample.Invoice);
        CollectionAssert.AreEquivalent(new[] { "scan.pdf", "archive.pdf", "content.txt", "document.md" }, entries.Select(e => e.Name).ToList());
        foreach (var e in entries)
        {
            Assert.AreEqual(e.Length, (await Sample.ReadBytesAsync(source, $"{Sample.Invoice}/{e.Name}")).LongLength, e.Name);
        }

        Assert.AreEqual("Total due: 1,234.50\nThanks", await Sample.ReadAsync(source, Sample.Invoice + "/content.txt"));
        CollectionAssert.AreEqual(p.Documents[0].Original, await Sample.ReadBytesAsync(source, Sample.Invoice + "/scan.pdf"));
        CollectionAssert.AreEqual(p.Documents[0].Archive, await Sample.ReadBytesAsync(source, Sample.Invoice + "/archive.pdf"));
        Assert.AreEqual(new DateTimeOffset(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), entries[0].Modified);
    }

    [TestMethod]
    public async Task TheSameDocumentIsTheSameUnderEveryWayIn()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var folders = new[]
        {
            Sample.Invoice,
            "By tag/Finance/2026-03-14 Invoice March (10)",
            "By tag/Finance/2026/2026-03-14 Invoice March (10)",
            "By tag/inbox/2026-03-14 Invoice March (10)",
            "By correspondent/Acme Pty Ltd/2026-03-14 Invoice March (10)",
            "By document type/Invoice/2026-03-14 Invoice March (10)",
            "Saved views/Finance/2026-03-14 Invoice March (10)",
        };
        var expected = await Sample.ReadBytesAsync(source, Sample.Invoice + "/document.md");
        foreach (var folder in folders)
        {
            CollectionAssert.AreEqual(expected, await Sample.ReadBytesAsync(source, folder + "/document.md"), folder);
        }
    }

    [TestMethod]
    public async Task AFolderOfDocumentsIsFoundInEitherCase()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        Assert.IsNotNull(await source.StatAsync("all/2026/2026-03-14 INVOICE MARCH (10)/Document.MD", CancellationToken.None));
        Assert.IsNull(await source.StatAsync("All/2026/nothing here", CancellationToken.None));
        Assert.IsNull(await source.StatAsync("All/2026/2026-03-14 Invoice March (10)/nothing.txt", CancellationToken.None));
    }

    [TestMethod]
    public async Task TheCountIsTheWholeTreesWithNoRequestPerDocument()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        p.Requests.Clear();
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);
        Assert.IsTrue(source.Counters.FilesKnown > 30, $"{source.Counters.FilesKnown} files");
        Assert.AreEqual(0, p.Log.Count, string.Join("\n", p.Log));
    }
}

[TestClass]
public sealed class PaperlessNamingTests
{
    [TestMethod]
    public async Task DocumentFoldersAreNamedByDayTitleAndId()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        CollectionAssert.AreEquivalent(new[] { "2026-03-14 Invoice March (10)", "2026-03-14 Invoice March (11)" }, await Sample.NamesAsync(source, "All/2026"));
        var y2025 = await Sample.NamesAsync(source, "All/2025");
        var long13 = y2025.Single(n => n.EndsWith("(13)", StringComparison.Ordinal));
        Assert.IsTrue(long13.Length < 120 && long13.Contains('…'), long13);
        Assert.IsTrue(y2025.Contains("2025-02-02 a_b_c__. (14)"), string.Join(" | ", y2025));
        Assert.IsTrue(y2025.Contains("2025-03-03 CON (15)"));
        Assert.IsTrue(y2025.Contains("2025-04-04 receipt (16)"), "an empty title takes the original's name");
    }

    [TestMethod]
    public async Task TheOriginalKeepsItsUploadedNameUnlessItIsOneOfTheFixedOnes()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        CollectionAssert.Contains(await Sample.NamesAsync(source, "All/2025/2025-05-05 Weird original (17)"), "archive (2).pdf");
        CollectionAssert.Contains(await Sample.NamesAsync(source, "All/2025/2025-06-06 No extension (18)"), "README.txt");
        CollectionAssert.Contains(await Sample.NamesAsync(source, "All/2025/2025-04-04 receipt (16)"), "receipt.jpg");
    }

    [TestMethod]
    public void NamesAreMadeSafe()
    {
        Assert.AreEqual("original.bin", PlDocuments.Extension(null) is ".bin" ? "original.bin" : "");
        Assert.AreEqual(1234L, PlDocuments.IdOf("2026-01-01 Title (2019) (1234)"));
        Assert.IsNull(PlDocuments.IdOf("Finance"));
    }

    [TestMethod]
    public async Task TwinNamesAreNumberedInIdOrder()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        CollectionAssert.AreEquivalent(new[] { "Acme Pty Ltd", "ACME PTY LTD (2)" }, await Sample.NamesAsync(source, "By correspondent"));
    }
}

[TestClass]
public sealed class PaperlessTagTests
{
    [TestMethod]
    public async Task AChildTagIsAFolderInsideItsParentOnly()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        CollectionAssert.AreEquivalent(new[] { "Finance", "inbox", "Electronics" }, await Sample.NamesAsync(source, "By tag"));
        CollectionAssert.AreEquivalent(new[] { "Datasheets", "2024-05-01 LM317 datasheet (12)" }, await Sample.NamesAsync(source, "By tag/Electronics"));
        CollectionAssert.AreEquivalent(new[] { "Regulators", "2024-05-01 LM317 datasheet (12)" }, await Sample.NamesAsync(source, "By tag/Electronics/Datasheets"));
        CollectionAssert.AreEquivalent(new[] { "2024-05-01 LM317 datasheet (12)" }, await Sample.NamesAsync(source, "By tag/Electronics/Datasheets/Regulators"));
        StringAssert.Contains(await Sample.ReadAsync(source, "All/2024/2024-05-01 LM317 datasheet (12)/document.md"), "**Tags:** Electronics, Electronics › Datasheets, Electronics › Datasheets › Regulators  \n");
    }

    [TestMethod]
    public async Task AChildOfAnUnseenParentOrALoopOfParentsShowsAtTheTop()
    {
        var p = Sample.Server();
        p.Tags.Add(FakePaperless.Named(20, "Orphan", parent: 999));
        p.Tags.Add(FakePaperless.Named(21, "Loop A", parent: 22));
        p.Tags.Add(FakePaperless.Named(22, "Loop B", parent: 21));
        p.Tags.Add(FakePaperless.Named(23, "Below the loop", parent: 21));
        var (source, _) = await Sample.OpenAsync(p);
        var top = await Sample.NamesAsync(source, "By tag");
        CollectionAssert.IsSubsetOf(new[] { "Orphan", "Loop A", "Loop B" }, top);
        CollectionAssert.DoesNotContain(top, "Below the loop");
        CollectionAssert.Contains(await Sample.NamesAsync(source, "By tag/Loop A"), "Below the loop");
    }

    [TestMethod]
    public async Task AChildTagNamedLikeADocumentIsNumberedAndTheDocumentKeepsItsName()
    {
        var p = Sample.Server();
        p.Tags.Add(FakePaperless.Named(30, "2024-05-01 LM317 datasheet (12)", parent: 4));
        var (source, _) = await Sample.OpenAsync(p);
        CollectionAssert.AreEquivalent(new[] { "Datasheets", "2024-05-01 LM317 datasheet (12)", "2024-05-01 LM317 datasheet (12) (2)" }, await Sample.NamesAsync(source, "By tag/Electronics"));
        Assert.IsTrue((await Sample.ListAsync(source, "By tag/Electronics")).Single(e => e.Name == "2024-05-01 LM317 datasheet (12)").IsDirectory);
        CollectionAssert.Contains(await Sample.NamesAsync(source, "By tag/Electronics/2024-05-01 LM317 datasheet (12)"), "document.md");
    }
}

[TestClass]
public sealed class PaperlessMarkdownTests
{
    [TestMethod]
    public async Task ADocumentsMarkdownHasEveryLabelNotesAndText()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var expected = string.Join("\n",
            "https://paperless.example.test/documents/10/details",
            "",
            "# Invoice March",
            "",
            "**Created:** Sat 14 Mar 2026  ",
            "**Added:** Sun 15 Mar 2026 08:00 (UTC+00:00)  ",
            "**Modified:** Sun 15 Mar 2026 09:00 (UTC+00:00)  ",
            "**Correspondent:** Acme Pty Ltd  ",
            "**Document type:** Invoice  ",
            "**Tags:** Finance, Finance › 2026, inbox  ",
            "**Storage path:** Finance/Invoices  ",
            "**Amount:** AUD 1,234.50  ",
            "**Paid:** Yes  ",
            "**Related:** LM317 datasheet (https://paperless.example.test/documents/12/details)  ",
            "**Due:** Wed 1 Apr 2026  ",
            "**Kind:** Utility  ",
            "**Comment:** line one line two  ",
            "**ASN:** 431  ",
            "**Original file:** scan.pdf (application/pdf, 3 pages)  ",
            "",
            "---",
            "",
            "## Notes",
            "",
            "### dek, Wed 18 Mar 2026 08:00 (UTC+00:00)",
            "",
            "Paid by card.",
            "",
            "## Content",
            "",
            "Total due: 1,234.50",
            "Thanks",
            "");
        Assert.AreEqual(expected, await Sample.ReadAsync(source, Sample.Invoice + "/document.md"));
    }

    [TestMethod]
    public async Task ABareDocumentHasNoEmptyLabelsAndNoContentSection()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var md = await Sample.ReadAsync(source, "All/2025/2025-06-06 No extension (18)/document.md");
        Assert.IsFalse(md.Contains("## Content", StringComparison.Ordinal));
        Assert.IsFalse(md.Contains("**Correspondent:**", StringComparison.Ordinal));
        Assert.IsTrue(md.EndsWith("---\n", StringComparison.Ordinal), md);
        Assert.AreEqual(0, (await Sample.ReadBytesAsync(source, "All/2025/2025-06-06 No extension (18)/content.txt")).Length);
    }

    [TestMethod]
    public void CustomFieldValuesAreWrittenByType()
    {
        var empty = new PlCatalog(new Dictionary<long, PlDocument>(), new Dictionary<long, PlNamed>(), new Dictionary<long, PlNamed>(), new Dictionary<long, PlNamed>(), new Dictionary<long, PlNamed>(), new Dictionary<long, PlCustomField>(), [], new Dictionary<long, long[]>(), [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var server = new Uri(FakePaperless.Server);
        PlCustomField Field(string type, Dictionary<string, string>? options = null, string? currency = null) => new(1, "F", type, options ?? [], currency);
        Assert.AreEqual("EUR 12.00", PlDocuments.FieldValue(Field("monetary"), "\"EUR12\"", empty, server));
        Assert.AreEqual("AUD 3.50", PlDocuments.FieldValue(Field("monetary", currency: "AUD"), "\"3.50\"", empty, server));
        Assert.AreEqual("No", PlDocuments.FieldValue(Field("boolean"), "false", empty, server));
        Assert.IsNull(PlDocuments.FieldValue(Field("string"), "null", empty, server));
        Assert.AreEqual("42", PlDocuments.FieldValue(Field("integer"), "42", empty, server));
        Assert.AreEqual("https://paperless.example.test/documents/7/details", PlDocuments.FieldValue(Field("documentlink"), "[7]", empty, server));
        // before API 7 a select's options were strings, chosen by index
        var legacy = PlCustomField.From(System.Text.Json.JsonDocument.Parse("{\"id\":1,\"name\":\"K\",\"data_type\":\"select\",\"extra_data\":{\"select_options\":[\"Red\",\"Blue\"]}}").RootElement)!;
        Assert.AreEqual("Blue", PlDocuments.FieldValue(legacy, "1", empty, server));
    }

    [TestMethod]
    public async Task TheInfoFileSaysWhatIsShownAndWhatIsNot()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var info = await Sample.ReadAsync(source, "Paperless.md");
        StringAssert.Contains(info, "**Paperless-ngx:** 2.99.0-test (API 10)");
        StringAssert.Contains(info, "**Signed in as:** Rea Der (reader)");
        StringAssert.Contains(info, "**Documents:** 9 visible to this account");
        StringAssert.Contains(info, "The saved view \"From the future\": it uses a filter rule this plugin does not know (rule type 99).");
    }
}

[TestClass]
public sealed class PaperlessViewTests
{
    [TestMethod]
    public void RulesBecomeTheWebAppsQueryParameters()
    {
        Assert.AreEqual("tags__id__all=1%2C2&correspondent__isnull=1", Reorder(PlViews.Query([new PlRule(6, "1"), new PlRule(6, "2"), new PlRule(3, null)], out _)));
        Assert.AreEqual("is_in_inbox=1", PlViews.Query([new PlRule(5, null)], out _));
        Assert.AreEqual("query=added%3A%5B-1%20week%20to%20now%5D", PlViews.Query([new PlRule(20, "added:[-1 week to now]")], out _));
        Assert.AreEqual("created__date__gte=2026-01-01&created__date__lte=2026-12-31", PlViews.Query([new PlRule(44, "2026-01-01"), new PlRule(43, "2026-12-31")], out _)!.Split('&').Order().Aggregate((a, b) => a + "&" + b));
        Assert.IsNull(PlViews.Query([new PlRule(51, "x")], out var why));
        StringAssert.Contains(why, "rule type 51");

        static string Reorder(string? q) => string.Join('&', q!.Split('&').OrderByDescending(s => s.StartsWith("tags", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AViewsFolderHoldsWhatItShowsAndAnUnknownViewIsLeftOut()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        CollectionAssert.AreEquivalent(new[] { "Finance", "Acme, not inbox" }, await Sample.NamesAsync(source, "Saved views"));
        CollectionAssert.AreEquivalent(new[] { "2026-03-14 Invoice March (10)", "2026-03-14 Invoice March (11)" }, await Sample.NamesAsync(source, "Saved views/Finance"));
        CollectionAssert.AreEquivalent(new[] { "2026-03-14 Invoice March (11)" }, await Sample.NamesAsync(source, "Saved views/Acme, not inbox"));
    }

    [TestMethod]
    public async Task AViewPaperlessWillNotListIsLeftOutAndSaidSo()
    {
        var p = Sample.Server();
        p.QueryFails = true;
        p.SavedViews.Add(new { id = 4, name = "Search", filter_rules = new[] { new { rule_type = 20, value = (string?)"total" } } });
        var (source, _) = await Sample.OpenAsync(p);
        CollectionAssert.DoesNotContain(await Sample.NamesAsync(source, "Saved views"), "Search");
        StringAssert.Contains(await Sample.ReadAsync(source, "Paperless.md"), "The saved view \"Search\": Paperless would not list it");
    }
}

[TestClass]
public sealed class PaperlessRefreshTests
{
    private static readonly string[] Lists = ["tags/", "correspondents/", "document_types/", "storage_paths/", "custom_fields/", "saved_views/"];

    [TestMethod]
    public async Task AQuietWalkAsksForChangesIdsNamesAndViewsAndNothingPerDocument()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        await Sample.ListAsync(source, Sample.Invoice);
        await source.WalkAsync(CancellationToken.None);
        p.Requests.Clear();
        await source.WalkAsync(CancellationToken.None);
        var log = p.Log;
        Assert.AreEqual(1, log.Count(r => r.Contains("modified__gt=", StringComparison.Ordinal)), string.Join("\n", log));
        Assert.AreEqual(1, log.Count(r => r.StartsWith("GET documents/?ordering=id&fields=id&", StringComparison.Ordinal)), string.Join("\n", log));
        foreach (var list in Lists)
        {
            Assert.AreEqual(1, log.Count(r => r.StartsWith("GET " + list, StringComparison.Ordinal)), list);
        }

        Assert.AreEqual(2, log.Count(r => r.Contains("fields=id&page_size", StringComparison.Ordinal) && !r.Contains("ordering=id", StringComparison.Ordinal)), "one request per view shown");
        Assert.AreEqual(0, log.Count(r => r.Contains("/download/", StringComparison.Ordinal) || r.Contains("content", StringComparison.Ordinal)), string.Join("\n", log));
        Assert.AreEqual(1 + 1 + 6 + 2, log.Count, string.Join("\n", log));
    }

    [TestMethod]
    public async Task AnEditShowsAfterTheNextWalk()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        CollectionAssert.Contains(await Sample.NamesAsync(source, "All/2026"), "2026-03-14 Invoice March (11)");
        var d = p.Documents.Single(x => x.Id == 11);
        d.Title = "Invoice April";
        d.Modified = d.Modified.AddDays(1);
        await source.WalkAsync(CancellationToken.None);
        var names = await Sample.NamesAsync(source, "All/2026");
        CollectionAssert.Contains(names, "2026-03-14 Invoice April (11)");
        CollectionAssert.DoesNotContain(names, "2026-03-14 Invoice March (11)");
    }

    [TestMethod]
    public async Task ADeletionShowsAndARestoredDocumentComesBack()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        var removed = p.Documents.Single(x => x.Id == 11);
        p.Documents.Remove(removed);
        await source.WalkAsync(CancellationToken.None);
        CollectionAssert.DoesNotContain(await Sample.NamesAsync(source, "All/2026"), "2026-03-14 Invoice March (11)");
        CollectionAssert.DoesNotContain(await Sample.NamesAsync(source, "By tag/Finance"), "2026-03-14 Invoice March (11)");

        // restored from the trash: listed again, its modified time as it was
        p.Documents.Add(removed);
        await source.WalkAsync(CancellationToken.None);
        CollectionAssert.Contains(await Sample.NamesAsync(source, "All/2026"), "2026-03-14 Invoice March (11)");
    }

    [TestMethod]
    public async Task ATagRenamedRenamesItsFolderAndChangesTheMarkdown()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        var before = (await Sample.ListAsync(source, Sample.Invoice)).Single(e => e.Name == "document.md").Length;
        p.Tags[0] = FakePaperless.Named(1, "Money matters");
        await source.WalkAsync(CancellationToken.None);
        CollectionAssert.Contains(await Sample.NamesAsync(source, "By tag"), "Money matters");
        var after = (await Sample.ListAsync(source, Sample.Invoice)).Single(e => e.Name == "document.md");
        Assert.AreEqual(before + "Money matters".Length * 2 - "Finance".Length * 2, after.Length);
        Assert.AreEqual(after.Length, (await Sample.ReadBytesAsync(source, Sample.Invoice + "/document.md")).LongLength);
    }

    [TestMethod]
    public async Task DetailsAreReadOnceWhereverTheDocumentIsOpened()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        p.Requests.Clear();
        await Sample.ListAsync(source, Sample.Invoice);
        await Sample.ListAsync(source, "By tag/inbox/2026-03-14 Invoice March (10)");
        await Sample.ListAsync(source, "Saved views/Finance/2026-03-14 Invoice March (10)");
        Assert.AreEqual(2, p.Log.Count(r => r.StartsWith("HEAD ", StringComparison.Ordinal)), string.Join("\n", p.Log));
        Assert.AreEqual(1, p.Log.Count(r => r.Contains("fields=id,modified,content", StringComparison.Ordinal)), string.Join("\n", p.Log));
    }

    [TestMethod]
    public async Task WhatWasSavedAnswersAtTheNextStartAndTheRefreshIsIncremental()
    {
        var p = Sample.Server();
        var state = Sample.NewState();
        var (first, _) = await Sample.OpenAsync(p, state: state);
        await Sample.ListAsync(first, Sample.Invoice);
        await first.DisposeAsync();

        p.Requests.Clear();
        var (second, _) = await Sample.OpenAsync(p, state: state);
        CollectionAssert.Contains(await Sample.NamesAsync(second, "All/2026"), "2026-03-14 Invoice March (10)");
        await Sample.ListAsync(second, Sample.Invoice);
        await second.Index.RefreshAsync(CancellationToken.None);
        var log = p.Log;
        Assert.AreEqual(0, log.Count(r => r.Contains($"fields={PlDocument.Fields}", StringComparison.Ordinal) && r.Contains("ordering=id", StringComparison.Ordinal)), "no whole read: " + string.Join("\n", log));
        Assert.AreEqual(0, log.Count(r => r.StartsWith("HEAD ", StringComparison.Ordinal)), "the details were saved: " + string.Join("\n", log));
        await second.DisposeAsync();
    }

    [TestMethod]
    public async Task AFileChangedSinceItWasListedIsServedAsItIsNow()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        await Sample.ListAsync(source, Sample.Invoice);
        var d = p.Documents.Single(x => x.Id == 10);
        d.Content = "Completely different and longer text than before.";
        d.Modified = d.Modified.AddHours(1);
        source.Index.ForgetText(10);
        Assert.AreEqual(d.Content, await Sample.ReadAsync(source, Sample.Invoice + "/content.txt"));
    }

    [TestMethod]
    public async Task TextsAreUsedForTheTimeSetAndAskedForAgainAfter()
    {
        var p = Sample.Server();
        var (kept, _) = await Sample.OpenAsync(p);
        await Sample.ListAsync(kept, Sample.Invoice);
        p.Requests.Clear();
        await Sample.ReadAsync(kept, Sample.Invoice + "/content.txt");
        await Sample.ReadAsync(kept, Sample.Invoice + "/document.md");
        Assert.AreEqual(0, p.Log.Count(r => r.Contains("content", StringComparison.Ordinal)), "read with the folder's sizes a moment ago");

        var (fresh, _) = await Sample.OpenAsync(p, s => s.RefreshSeconds = 0);
        await Sample.ListAsync(fresh, Sample.Invoice);
        p.Requests.Clear();
        await Sample.ReadAsync(fresh, Sample.Invoice + "/content.txt");
        await Sample.ReadAsync(fresh, Sample.Invoice + "/content.txt");
        Assert.AreEqual(2, p.Log.Count(r => r.Contains("content", StringComparison.Ordinal)), string.Join("\n", p.Log));
    }

    [TestMethod]
    public async Task ADocumentDeletedSinceItWasListedIsNotFound()
    {
        var p = Sample.Server();
        var (source, _) = await Sample.OpenAsync(p);
        await Sample.ListAsync(source, "All/2026");
        p.Documents.RemoveAll(x => x.Id == 11);
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("All/2026/2026-03-14 Invoice March (11)/content.txt", VfsOpenMode.Read, CancellationToken.None));
        Assert.AreEqual(VfsError.NotFound, ex.Error);
    }
}

[TestClass]
public sealed class PaperlessErrorTests
{
    [TestMethod]
    public async Task ARefusedTokenFailsForGood()
    {
        var p = Sample.Server();
        p.RefuseToken = true;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => Sample.OpenAsync(p));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "refused the API token");
    }

    [TestMethod]
    public async Task ASignInPageInFrontFailsForGoodAndSaysSo()
    {
        var p = Sample.Server();
        p.SignInPage = true;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => Sample.OpenAsync(p));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "web page");
    }

    [TestMethod]
    public async Task APartTheAccountMayNotReadIsLeftOutAndSaidSo()
    {
        var p = Sample.Server();
        p.Forbidden.Add("saved_views/");
        p.Forbidden.Add("correspondents/");
        var (source, _) = await Sample.OpenAsync(p);
        var root = await Sample.NamesAsync(source, "");
        CollectionAssert.DoesNotContain(root, "Saved views");
        CollectionAssert.DoesNotContain(root, "By correspondent");
        var info = await Sample.ReadAsync(source, "Paperless.md");
        StringAssert.Contains(info, "Saved views: this account may not read them.");
        Assert.IsFalse((await Sample.ReadAsync(source, Sample.Invoice + "/document.md")).Contains("**Correspondent:**", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AnUnseenCorrespondentIsSaidToBeUnseen()
    {
        var p = Sample.Server();
        p.Documents.Single(d => d.Id == 11).Correspondent = 77;
        var (source, _) = await Sample.OpenAsync(p);
        StringAssert.Contains(await Sample.ReadAsync(source, "All/2026/2026-03-14 Invoice March (11)/document.md"), "**Correspondent:** (not visible to this account)");
    }

    [TestMethod]
    public async Task AServerThatAsksForAWaitIsWaitedFor()
    {
        var p = Sample.Server();
        p.Next.Enqueue(HttpStatusCode.TooManyRequests);
        p.Next.Enqueue(HttpStatusCode.ServiceUnavailable);
        var (source, _) = await Sample.OpenAsync(p);
        CollectionAssert.Contains(await Sample.NamesAsync(source, ""), "All");
    }

    [TestMethod]
    public async Task OnlyGetAndHeadLeaveTheProcess()
    {
        var p = Sample.Server();
        using var client = new HttpClient(new PlApi.ReadOnlyHandler(p));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.PostAsync(FakePaperless.Server + "api/documents/bulk_edit/", new StringContent("{}")));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.DeleteAsync(FakePaperless.Server + "api/documents/10/"));
        Assert.AreEqual(0, p.Log.Count);

        // and a whole run of the source sends nothing else
        var (source, _) = await Sample.OpenAsync(p);
        await Sample.ReadAsync(source, Sample.Invoice + "/document.md");
        await Sample.ReadBytesAsync(source, Sample.Invoice + "/archive.pdf");
        await source.WalkAsync(CancellationToken.None);
        Assert.IsTrue(p.Log.All(r => r.StartsWith("GET ", StringComparison.Ordinal) || r.StartsWith("HEAD ", StringComparison.Ordinal)), string.Join("\n", p.Log));
    }

    [TestMethod]
    public async Task HeadAnswersWithoutALengthFallBackToTheMetadata()
    {
        var p = Sample.Server();
        p.NoHeadLength = true;
        var (source, _) = await Sample.OpenAsync(p);
        var entries = await Sample.ListAsync(source, Sample.Invoice);
        Assert.AreEqual(p.Documents[0].Original.Length, entries.Single(e => e.Name == "scan.pdf").Length);
        Assert.AreEqual(p.Documents[0].Archive!.Length, entries.Single(e => e.Name == "archive.pdf").Length);
        Assert.IsTrue(p.Log.Any(r => r.Contains("/metadata/", StringComparison.Ordinal)));
    }
}

[TestClass]
public sealed class PaperlessVersionTests
{
    [TestMethod]
    public async Task AServerOfApi9IsReadWithItsDatetimes()
    {
        var p = Sample.Server();
        p.NewestVersion = 9;
        var (source, _) = await Sample.OpenAsync(p);
        CollectionAssert.Contains(await Sample.NamesAsync(source, "All/2026"), "2026-03-14 Invoice March (10)");
        StringAssert.Contains(await Sample.ReadAsync(source, "Paperless.md"), "(API 9)");
    }

    [TestMethod]
    public async Task AServerTooOldFailsForGood()
    {
        var p = Sample.Server();
        p.NewestVersion = 8;
        p.OldestVersion = 1;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => Sample.OpenAsync(p));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "older than it supports");
    }
}

[TestClass]
public sealed class PaperlessSettingsTests
{
    [TestMethod]
    [DataRow("paperless.example.com", "https://paperless.example.com/")]
    [DataRow("https://paperless.example.com/documents/12/details", "https://paperless.example.com/")]
    [DataRow("https://example.com/paperless/api/documents/?page=2", "https://example.com/paperless/")]
    [DataRow("http://10.0.0.5:8000/dashboard", "http://10.0.0.5:8000/")]
    [DataRow("https://user:pw@paperless.example.com:8443/documents/", "https://paperless.example.com:8443/")]
    [DataRow("https://paperless.example.com:443/#top", "https://paperless.example.com/")]
    [DataRow("http://[fd00::5]:8000/dashboard", "http://[fd00::5]:8000/")]
    [DataRow("https://example.com/my%20docs/api/", "https://example.com/my%20docs/")]
    public void AnAddressIsTidied(string given, string tidied) => Assert.AreEqual(tidied, PaperlessSettings.Tidy(given)!.AbsoluteUri);

    [TestMethod]
    public void TheSettingsAreChecked()
    {
        var plugin = new PaperlessPlugin();
        var messages = plugin.Validate(new PaperlessSettings { Address = "ftp://x", Concurrency = 99 }).Select(m => m.Property).ToList();
        CollectionAssert.AreEquivalent(new[] { nameof(PaperlessSettings.Address), nameof(PaperlessSettings.ApiToken), nameof(PaperlessSettings.Concurrency) }, messages);
        Assert.AreEqual("library.example.com", plugin.SuggestName(new PaperlessSettings { Address = "https://library.example.com/dashboard" }));
    }

    [TestMethod]
    public async Task TheTestButtonSaysWhoAndHowMany()
    {
        var p = Sample.Server();
        var result = await PaperlessPlugin.TestAsync(new PaperlessSettings { Address = FakePaperless.Server, ApiToken = "secret-token" }, new Progress<string>(), p, CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "as reader: 9 documents visible to this account");
    }
}
