using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AnyFS.Sdk;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// The names a Paperless source gives things (spec §4) and the Markdown it writes (spec §5), in the shape of AnyFS's
/// other sources: the document's address on the first line, its title, <c>**Label:** value</c> lines, a rule, its notes,
/// then its text. Nothing here depends on the folder a document was reached by: a document's folder and files are the
/// same, byte for byte, under every way in.
/// </summary>
internal static class PlDocuments
{
    /// <summary>
    /// Bumped when what the files hold, or how folders and files are named, changes: the sizes in the listings and the
    /// index a run before saved would no longer be the files', so they are not read back.
    /// </summary>
    public const int Format = 1;

    /// <summary>The longest title kept in a document's folder name.</summary>
    public const int MaxTitle = 100;

    public const string InfoFile = "Paperless.md";
    public const string AllFolder = "All";
    public const string ByTagFolder = "By tag";
    public const string ByCorrespondentFolder = "By correspondent";
    public const string ByDocumentTypeFolder = "By document type";
    public const string SavedViewsFolder = "Saved views";

    public const string ArchiveFile = "archive.pdf";
    public const string TextFile = "content.txt";
    public const string MarkdownFile = "document.md";

    /// <summary>The names a document's own files have, which its original never takes.</summary>
    public static readonly string[] Reserved = [ArchiveFile, TextFile, MarkdownFile];

    private static readonly ConditionalWeakTable<PlCatalog, IReadOnlyDictionary<long, long?>> PlacedParents = new();

    /// <summary>A document's folder: <c>2026-03-14 Invoice March (1234)</c>; the id makes it unique wherever it is.</summary>
    public static string FolderName(PlDocument d)
    {
        var title = SafeNames.OneLine(d.Title);
        if (title.Length == 0)
        {
            title = d.OriginalFileName is { Length: > 0 } original ? Path.GetFileNameWithoutExtension(SafeNames.OneLine(original)) : "";
        }

        if (title.Length == 0)
        {
            title = "Untitled";
        }

        return SafeNames.Safe($"{d.Created.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {SafeNames.Title(title, MaxTitle)} ({d.Id.ToString(CultureInfo.InvariantCulture)})", trim: true);
    }

    /// <summary>The id a document folder's name ends with in parentheses, or null.</summary>
    public static long? IdOf(string folderName)
    {
        if (!folderName.EndsWith(')'))
        {
            return null;
        }

        var open = folderName.LastIndexOf('(');
        return open >= 0 && long.TryParse(folderName.AsSpan(open + 1, folderName.Length - open - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>
    /// The original file's name: as it was uploaded, made a name Windows takes; <c>original.&lt;ext&gt;</c> where there is
    /// none or it has no extension (the extension from the MIME type); numbered where it is one of <see cref="Reserved"/>.
    /// </summary>
    public static string OriginalName(PlDocument d)
    {
        var name = d.OriginalFileName is { Length: > 0 } given ? Path.GetFileName(given.Replace('\\', '/')) : "";
        if (name.Length == 0 || Path.GetExtension(name).Length <= 1)
        {
            name = (name.Length == 0 ? "original" : name.TrimEnd('.')) + Extension(d.MimeType);
        }

        return SafeNames.Unique([name], Reserved, n => SafeNames.Safe(n, trim: true))[0];
    }

    /// <summary>The extension a MIME type's files usually have, with its dot; <c>.bin</c> for one not known.</summary>
    public static string Extension(string? mimeType) => (mimeType ?? "").ToLowerInvariant() switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/tiff" => ".tiff",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        "image/heic" => ".heic",
        "text/plain" => ".txt",
        "text/csv" => ".csv",
        "text/html" => ".html",
        "message/rfc822" => ".eml",
        "application/msword" => ".doc",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
        "application/vnd.ms-excel" => ".xls",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
        "application/vnd.ms-powerpoint" => ".ppt",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
        "application/vnd.oasis.opendocument.text" => ".odt",
        "application/vnd.oasis.opendocument.spreadsheet" => ".ods",
        "application/vnd.oasis.opendocument.presentation" => ".odp",
        "application/rtf" or "text/rtf" => ".rtf",
        _ => ".bin",
    };

    /// <summary>The document's page in Paperless's web app.</summary>
    public static Uri WebAddress(Uri server, long id) => new(server, $"documents/{id.ToString(CultureInfo.InvariantCulture)}/details");

    /// <summary>
    /// Where each tag sits in the tree (spec §3.1): under its parent where that is a tag the account can see and the tag is
    /// in no loop of parents; at the top otherwise.
    /// </summary>
    public static IReadOnlyDictionary<long, long?> Parents(PlCatalog c) => PlacedParents.GetValue(c, static c =>
    {
        var placed = new Dictionary<long, long?>();
        foreach (var tag in c.Tags.Values)
        {
            placed[tag.Id] = tag.Parent is { } parent && parent != tag.Id && c.Tags.ContainsKey(parent) && !InLoop(c, tag.Id) ? parent : null;
        }

        return placed;
    });

    // whether following parents up from the tag's comes back to it
    private static bool InLoop(PlCatalog c, long id)
    {
        var seen = new HashSet<long>();
        var at = c.Tags.GetValueOrDefault(id)?.Parent;
        while (at is { } current && c.Tags.TryGetValue(current, out var tag))
        {
            if (current == id)
            {
                return true;
            }

            if (!seen.Add(current))
            {
                return false;
            }

            at = tag.Parent;
        }

        return false;
    }

    /// <summary>A tag by its path from the top: <c>Electronics › Datasheets</c>.</summary>
    public static string TagPath(PlCatalog c, long id)
    {
        var parents = Parents(c);
        var names = new List<string>();
        var seen = new HashSet<long>();
        for (long? at = id; at is { } current && seen.Add(current) && c.Tags.TryGetValue(current, out var tag); at = parents.GetValueOrDefault(current))
        {
            names.Add(SafeNames.OneLine(tag.Name));
        }

        names.Reverse();
        return string.Join(" › ", names);
    }

    /// <summary>
    /// The Markdown's bytes: UTF-8 without a byte order mark, <c>\n</c> line ends (the text's own as they are), one line
    /// end at the end.
    /// </summary>
    public static byte[] Markdown(PlDocument d, PlCatalog c, Uri server, string content, TimeZoneInfo zone)
    {
        var sb = Head(d, c, server, zone);
        if (content.Length > 0)
        {
            sb.Append("\n## Content\n\n").Append(content);
            if (!content.EndsWith('\n'))
            {
                sb.Append('\n');
            }
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>The Markdown's length, from the document's details alone (the length of its text), without its text.</summary>
    public static long MarkdownLength(PlDocument d, PlCatalog c, Uri server, PlDetails details, TimeZoneInfo zone)
    {
        long length = Encoding.UTF8.GetByteCount(Head(d, c, server, zone).ToString());
        if (details.ContentBytes > 0)
        {
            length += Encoding.UTF8.GetByteCount("\n## Content\n\n") + details.ContentBytes + (details.ContentEndsWithNewline ? 0 : 1);
        }

        return length;
    }

    /// <summary>Everything before the text: the address, the title, the labels, the rule, the notes.</summary>
    private static StringBuilder Head(PlDocument d, PlCatalog c, Uri server, TimeZoneInfo zone)
    {
        var sb = new StringBuilder();
        sb.Append(WebAddress(server, d.Id).AbsoluteUri).Append("\n\n");
        sb.Append("# ").Append(SafeNames.OneLine(d.Title) is { Length: > 0 } title ? title : "Untitled").Append("\n\n");
        Line(sb, "Created", Day(d.Created));
        Line(sb, "Added", Time(d.Added, zone));
        Line(sb, "Modified", Time(d.Modified, zone));
        Line(sb, "Correspondent", Named(c.Correspondents, d.Correspondent, c.IsWithheld(PlCatalog.CorrespondentsPart)));
        Line(sb, "Document type", Named(c.DocumentTypes, d.DocumentType, c.IsWithheld(PlCatalog.DocumentTypesPart)));
        var tags = d.Tags.Where(c.Tags.ContainsKey).Select(t => TagPath(c, t)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Line(sb, "Tags", tags.Count == 0 ? null : string.Join(", ", tags));
        Line(sb, "Storage path", Named(c.StoragePaths, d.StoragePath, c.IsWithheld(PlCatalog.StoragePathsPart)));
        foreach (var value in d.CustomFields.OrderBy(f => f.Field))
        {
            if (c.Fields.TryGetValue(value.Field, out var field))
            {
                Line(sb, SafeNames.OneLine(field.Name), FieldValue(field, value.Json, c, server));
            }
        }

        Line(sb, "ASN", d.Asn?.ToString(CultureInfo.InvariantCulture));
        var about = new List<string>();
        if (d.MimeType is { Length: > 0 } mime)
        {
            about.Add(mime);
        }

        if (d.PageCount is { } pages)
        {
            about.Add(pages == 1 ? "1 page" : $"{pages.ToString(CultureInfo.InvariantCulture)} pages");
        }

        Line(sb, "Original file", $"{OriginalName(d)}{(about.Count == 0 ? "" : $" ({string.Join(", ", about)})")}");
        Line(sb, "Versions", d.Versions > 1 ? d.Versions.ToString(CultureInfo.InvariantCulture) : null);
        sb.Append("\n---\n");

        if (d.Notes.Length > 0)
        {
            sb.Append("\n## Notes\n");
            foreach (var note in d.Notes.OrderBy(n => n.Created ?? DateTimeOffset.MinValue).ThenBy(n => n.Id))
            {
                var who = note.User is { Length: > 0 } user ? SafeNames.OneLine(user) : "Someone";
                sb.Append("\n### ").Append(who);
                if (Time(note.Created, zone) is { } when)
                {
                    sb.Append(", ").Append(when);
                }

                sb.Append("\n\n");
                var text = note.Text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                if (text.Length > 0)
                {
                    sb.Append(text).Append('\n');
                }
            }
        }

        return sb;
    }

    /// <summary>The root's Markdown: the server, the account, how much it shows, and what it leaves out and why.</summary>
    public static byte[] Info(PlCatalog c, Uri server, string? release, int apiVersion, string? user, IReadOnlyList<string> shown)
    {
        var sb = new StringBuilder();
        sb.Append(server.AbsoluteUri).Append("\n\n");
        sb.Append("# Paperless-ngx at ").Append(server.Host).Append("\n\n");
        Line(sb, "Paperless-ngx", $"{release ?? "version not said"} (API {apiVersion.ToString(CultureInfo.InvariantCulture)})");
        Line(sb, "Signed in as", user);
        Line(sb, "Documents", $"{c.Documents.Count.ToString("N0", CultureInfo.InvariantCulture)} visible to this account");
        Line(sb, "Shown", string.Join(", ", shown));
        sb.Append("\n---\n");

        var notShown = new List<string>();
        foreach (var (part, what) in new[]
        {
            (PlCatalog.TagsPart, "Tags"), (PlCatalog.CorrespondentsPart, "Correspondents"), (PlCatalog.DocumentTypesPart, "Document types"),
            (PlCatalog.StoragePathsPart, "Storage paths"), (PlCatalog.FieldsPart, "Custom fields"), (PlCatalog.ViewsPart, "Saved views"),
        })
        {
            if (c.IsWithheld(part))
            {
                notShown.Add($"{what}: this account may not read them.");
            }
        }

        notShown.AddRange(c.LeftOut);
        if (notShown.Count > 0)
        {
            sb.Append("\n## Not shown\n\n");
            foreach (var line in notShown)
            {
                sb.Append("- ").Append(SafeNames.OneLine(line)).Append('\n');
            }
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>A custom field's value as the Markdown writes it (spec §5), or null for none.</summary>
    public static string? FieldValue(PlCustomField field, string json, PlCatalog c, Uri server)
    {
        JsonElement value;
        try
        {
            using var doc = JsonDocument.Parse(json);
            value = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
        switch (field.DataType)
        {
            case "boolean":
                return value.ValueKind switch { JsonValueKind.True => "Yes", JsonValueKind.False => "No", _ => text };
            case "date":
                return DateOnly.TryParseExact(text.Length >= 10 ? text[..10] : text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? Day(day) : text;
            case "monetary":
                return Money(text, field.DefaultCurrency);
            case "select":
                return field.Options.TryGetValue(text, out var label) ? label : text;
            case "documentlink":
                if (value.ValueKind != JsonValueKind.Array)
                {
                    return text;
                }

                var links = value.EnumerateArray().Select(PlJson.AsLong).OfType<long>().Select(id => c.Documents.TryGetValue(id, out var linked)
                    ? $"{SafeNames.OneLine(linked.Title)} ({WebAddress(server, id).AbsoluteUri})"
                    : WebAddress(server, id).AbsoluteUri).ToList();
                return links.Count == 0 ? null : string.Join("; ", links);
            default:
                return text.Length == 0 ? null : text;
        }
    }

    /// <summary><c>AUD 1,234.50</c> from Paperless's <c>AUD1234.50</c> (a currency code, then the amount); the default currency where none is given.</summary>
    public static string Money(string text, string? defaultCurrency)
    {
        var i = 0;
        while (i < text.Length && char.IsAsciiLetter(text[i]))
        {
            i++;
        }

        var currency = i > 0 ? text[..i] : defaultCurrency;
        return decimal.TryParse(text[i..], NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
            ? $"{(currency is { Length: > 0 } ? currency + " " : "")}{amount.ToString("N2", CultureInfo.InvariantCulture)}"
            : text;
    }

    /// <summary>A day as the documents write it: <c>Sat 14 Mar 2026</c>.</summary>
    public static string Day(DateOnly day) => day.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>A time as the documents write it, in the given time zone: <c>Sat 14 Mar 2026 10:30 (UTC+11:00)</c>, as AnyFS's other sources.</summary>
    public static string? Time(DateTimeOffset? time, TimeZoneInfo zone)
        => time is { } t ? TimeZoneInfo.ConvertTime(t, zone).ToString("ddd d MMM yyyy HH:mm '(UTC'zzz')'", CultureInfo.InvariantCulture) : null;

    private static string? Named(IReadOnlyDictionary<long, PlNamed> names, long? id, bool withheld)
        => id is not { } given ? null : names.TryGetValue(given, out var named) ? named.Name : withheld ? null : "(not visible to this account)";

    /// <summary>A <c>**Label:** value</c> line with a hard break; nothing for no value.</summary>
    private static void Line(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sb.Append("**").Append(label).Append(":** ").Append(SafeNames.OneLine(value)).Append("  \n");
        }
    }
}
