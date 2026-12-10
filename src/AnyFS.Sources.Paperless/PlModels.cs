using System.Globalization;
using System.Text.Json;

namespace AnyFS.Sources.Paperless;

/// <summary>Reading Paperless's JSON leniently: a field missing, null or of another type is null, not an exception.</summary>
internal static class PlJson
{
    public static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    public static long? Long(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? AsLong(v) : null;

    public static long? AsLong(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetInt64(out var n) => n,
        JsonValueKind.String when long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };

    public static bool? Bool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public static IEnumerable<JsonElement> Arr(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    public static long[] Longs(JsonElement e, string name) => Arr(e, name).Select(AsLong).OfType<long>().ToArray();

    public static DateTimeOffset? Time(JsonElement e, string name)
        => Str(e, name) is { Length: > 0 } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>
    /// A day as Paperless gives it: a date (<c>2026-03-14</c>, API 9 and later) or a datetime (before), whose day is taken
    /// as written, in the server's time zone, not moved into this computer's.
    /// </summary>
    public static DateOnly? Day(JsonElement e, string name)
        => Str(e, name) is { Length: >= 10 } s && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

/// <summary>A note on a document.</summary>
internal sealed record PlNote(long Id, string Text, DateTimeOffset? Created, string? User);

/// <summary>A custom field's value on a document, as its JSON (its shape depends on the field's type).</summary>
internal sealed record PlFieldValue(long Field, string Json);

/// <summary>
/// A document as the index holds it: everything the list endpoint gives without its <c>content</c>, the field that makes
/// document lists heavy. The text is read per document, when it is needed (<see cref="PlDetails"/>).
/// </summary>
internal sealed record PlDocument(
    long Id,
    string Title,
    DateOnly Created,
    DateTimeOffset Modified,
    DateTimeOffset? Added,
    long? Correspondent,
    long? DocumentType,
    long? StoragePath,
    long[] Tags,
    long? Asn,
    string? OriginalFileName,
    string? ArchivedFileName,
    string? MimeType,
    int? PageCount,
    PlFieldValue[] CustomFields,
    PlNote[] Notes,
    int Versions)
{
    /// <summary>The fields the index asks for (<c>fields=</c>): all but <c>content</c>.</summary>
    public const string Fields = "id,title,created,modified,added,correspondent,document_type,storage_path,tags,archive_serial_number,original_file_name,archived_file_name,mime_type,page_count,custom_fields,notes,versions";

    public bool HasArchive => !string.IsNullOrEmpty(ArchivedFileName);

    /// <summary>A document from the list's JSON, or null where it has no id, modified time or creation day.</summary>
    public static PlDocument? From(JsonElement e)
    {
        if (PlJson.Long(e, "id") is not { } id || PlJson.Time(e, "modified") is not { } modified)
        {
            return null;
        }

        var created = PlJson.Day(e, "created") ?? PlJson.Day(e, "created_date") ?? DateOnly.FromDateTime(modified.UtcDateTime);
        var notes = PlJson.Arr(e, "notes").Select(n => new PlNote(
            PlJson.Long(n, "id") ?? 0,
            PlJson.Str(n, "note") ?? "",
            PlJson.Time(n, "created"),
            NoteUser(n))).ToArray();
        var fields = PlJson.Arr(e, "custom_fields")
            .Where(f => PlJson.Long(f, "field") is not null)
            .Select(f => new PlFieldValue(PlJson.Long(f, "field")!.Value, f.TryGetProperty("value", out var v) ? v.GetRawText() : "null"))
            .ToArray();
        var versions = PlJson.Arr(e, "versions").Count();
        return new PlDocument(
            id,
            PlJson.Str(e, "title") ?? "",
            created,
            modified,
            PlJson.Time(e, "added"),
            PlJson.Long(e, "correspondent"),
            PlJson.Long(e, "document_type"),
            PlJson.Long(e, "storage_path"),
            PlJson.Longs(e, "tags"),
            PlJson.Long(e, "archive_serial_number"),
            PlJson.Str(e, "original_file_name"),
            PlJson.Str(e, "archived_file_name"),
            PlJson.Str(e, "mime_type"),
            PlJson.Long(e, "page_count") is { } pages ? (int)Math.Min(pages, int.MaxValue) : null,
            fields,
            notes,
            versions);
    }

    // a note's user: an object from API 8 (username, first and last name), an id before
    private static string? NoteUser(JsonElement note)
    {
        if (!note.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var full = $"{PlJson.Str(user, "first_name")} {PlJson.Str(user, "last_name")}".Trim();
        return full.Length > 0 ? full : PlJson.Str(user, "username");
    }
}

/// <summary>A tag, correspondent, document type or storage path: its id, its name, and a tag's parent.</summary>
internal sealed record PlNamed(long Id, string Name, long? Parent = null)
{
    public static PlNamed? From(JsonElement e)
        => PlJson.Long(e, "id") is { } id ? new PlNamed(id, PlJson.Str(e, "name") ?? $"#{id}", PlJson.Long(e, "parent")) : null;
}

/// <summary>A custom field: its name, its type, a select field's options by id, a monetary field's default currency.</summary>
internal sealed record PlCustomField(long Id, string Name, string DataType, IReadOnlyDictionary<string, string> Options, string? DefaultCurrency)
{
    public static PlCustomField? From(JsonElement e)
    {
        if (PlJson.Long(e, "id") is not { } id)
        {
            return null;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currency = null;
        if (e.TryGetProperty("extra_data", out var extra) && extra.ValueKind == JsonValueKind.Object)
        {
            var i = 0;
            foreach (var option in PlJson.Arr(extra, "select_options"))
            {
                // API 7 and later: {id, label}; before, a string chosen by its index
                if (option.ValueKind == JsonValueKind.Object && PlJson.Str(option, "id") is { } optionId)
                {
                    options[optionId] = PlJson.Str(option, "label") ?? optionId;
                }
                else if (option.ValueKind == JsonValueKind.String)
                {
                    options[i.ToString(CultureInfo.InvariantCulture)] = option.GetString() ?? "";
                }

                i++;
            }

            currency = PlJson.Str(extra, "default_currency");
        }

        return new PlCustomField(id, PlJson.Str(e, "name") ?? $"Field {id}", PlJson.Str(e, "data_type") ?? "string", options, currency);
    }
}

/// <summary>A saved-view filter rule: its type number and value, as Paperless stores them.</summary>
internal sealed record PlRule(int Type, string? Value);

/// <summary>A saved view: its name and its filter rules.</summary>
internal sealed record PlSavedView(long Id, string Name, IReadOnlyList<PlRule> Rules)
{
    public static PlSavedView? From(JsonElement e)
    {
        if (PlJson.Long(e, "id") is not { } id)
        {
            return null;
        }

        var rules = PlJson.Arr(e, "filter_rules")
            .Where(r => PlJson.Long(r, "rule_type") is not null)
            .Select(r => new PlRule((int)PlJson.Long(r, "rule_type")!.Value, r.TryGetProperty("value", out var v) && v.ValueKind != JsonValueKind.Null ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) : null))
            .ToList();
        return new PlSavedView(id, PlJson.Str(e, "name") ?? $"View {id}", rules);
    }
}

/// <summary>
/// What a document's folder needs beyond the index: its files' exact sizes, read once per version of the document (its
/// <c>modified</c>) and shared by every folder it appears in.
/// </summary>
/// <param name="ContentBytes">The UTF-8 length of the document's text, verbatim.</param>
/// <param name="ContentEndsWithNewline">Whether the text ends with a line end (document.md adds one where it does not).</param>
internal sealed record PlDetails(DateTimeOffset Modified, long OriginalSize, long? ArchiveSize, long ContentBytes, bool ContentEndsWithNewline);
