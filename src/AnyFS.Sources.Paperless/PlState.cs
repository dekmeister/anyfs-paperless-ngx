using System.Globalization;
using System.Text.Json;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// The index as saved in the source's state folder, read back at the next start where its key is the same. Written and
/// read by hand: source-generated serialisation brings in <c>System.Text.Encodings.Web</c>, which the trimmed host does
/// not carry (anyfs plugin check).
/// </summary>
internal static class PlState
{
    public static void Write(Stream stream, string key, PlCatalog c, IReadOnlyDictionary<long, PlDetails> details)
    {
        using var w = new Utf8JsonWriter(stream);
        w.WriteStartObject();
        w.WriteString("key", key);
        w.WriteString("readAt", c.ReadAt);
        w.WriteString("wholeAt", c.WholeAt);

        w.WriteStartArray("documents");
        foreach (var d in c.Documents.Values.OrderBy(d => d.Id))
        {
            w.WriteStartObject();
            w.WriteNumber("id", d.Id);
            w.WriteString("title", d.Title);
            w.WriteString("created", d.Created.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteString("modified", d.Modified);
            Time(w, "added", d.Added);
            Number(w, "correspondent", d.Correspondent);
            Number(w, "documentType", d.DocumentType);
            Number(w, "storagePath", d.StoragePath);
            w.WriteStartArray("tags");
            foreach (var t in d.Tags)
            {
                w.WriteNumberValue(t);
            }

            w.WriteEndArray();
            Number(w, "asn", d.Asn);
            Text(w, "originalFileName", d.OriginalFileName);
            Text(w, "archivedFileName", d.ArchivedFileName);
            Text(w, "mimeType", d.MimeType);
            Number(w, "pageCount", d.PageCount);
            w.WriteStartArray("customFields");
            foreach (var f in d.CustomFields)
            {
                w.WriteStartObject();
                w.WriteNumber("field", f.Field);
                w.WriteString("json", f.Json);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("notes");
            foreach (var n in d.Notes)
            {
                w.WriteStartObject();
                w.WriteNumber("id", n.Id);
                w.WriteString("text", n.Text);
                Time(w, "created", n.Created);
                Text(w, "user", n.User);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteNumber("versions", d.Versions);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        foreach (var (name, list) in new[] { ("tags", c.Tags), ("correspondents", c.Correspondents), ("documentTypes", c.DocumentTypes), ("storagePaths", c.StoragePaths) })
        {
            w.WriteStartArray(name);
            foreach (var n in list.Values.OrderBy(n => n.Id))
            {
                w.WriteStartObject();
                w.WriteNumber("id", n.Id);
                w.WriteString("name", n.Name);
                Number(w, "parent", n.Parent);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        w.WriteStartArray("fields");
        foreach (var f in c.Fields.Values.OrderBy(f => f.Id))
        {
            w.WriteStartObject();
            w.WriteNumber("id", f.Id);
            w.WriteString("name", f.Name);
            w.WriteString("dataType", f.DataType);
            Text(w, "defaultCurrency", f.DefaultCurrency);
            w.WriteStartObject("options");
            foreach (var (id, label) in f.Options)
            {
                w.WriteString(id, label);
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        w.WriteEndArray();

        w.WriteStartArray("views");
        foreach (var v in c.Views)
        {
            w.WriteStartObject();
            w.WriteNumber("id", v.Id);
            w.WriteString("name", v.Name);
            w.WriteStartArray("rules");
            foreach (var r in v.Rules)
            {
                w.WriteStartObject();
                w.WriteNumber("type", r.Type);
                Text(w, "value", r.Value);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("members");
            foreach (var id in c.ViewMembers.GetValueOrDefault(v.Id) ?? [])
            {
                w.WriteNumberValue(id);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();

        Strings(w, "withheld", c.Withheld);
        Strings(w, "leftOut", c.LeftOut);

        w.WriteStartArray("details");
        foreach (var (id, x) in details.OrderBy(d => d.Key))
        {
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteString("modified", x.Modified);
            w.WriteNumber("originalSize", x.OriginalSize);
            Number(w, "archiveSize", x.ArchiveSize);
            w.WriteNumber("contentBytes", x.ContentBytes);
            w.WriteBoolean("endsWithNewline", x.ContentEndsWithNewline);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>What <see cref="Write"/> wrote, or null where it was written for another key.</summary>
    public static (PlCatalog Catalog, Dictionary<long, PlDetails> Details)? Read(Stream stream, string key)
    {
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (PlJson.Str(root, "key") != key)
        {
            return null;
        }

        var documents = new Dictionary<long, PlDocument>();
        foreach (var d in PlJson.Arr(root, "documents"))
        {
            var id = PlJson.Long(d, "id")!.Value;
            documents[id] = new PlDocument(
                id,
                PlJson.Str(d, "title") ?? "",
                PlJson.Day(d, "created")!.Value,
                PlJson.Time(d, "modified")!.Value,
                PlJson.Time(d, "added"),
                PlJson.Long(d, "correspondent"),
                PlJson.Long(d, "documentType"),
                PlJson.Long(d, "storagePath"),
                PlJson.Longs(d, "tags"),
                PlJson.Long(d, "asn"),
                PlJson.Str(d, "originalFileName"),
                PlJson.Str(d, "archivedFileName"),
                PlJson.Str(d, "mimeType"),
                PlJson.Long(d, "pageCount") is { } pages ? (int)pages : null,
                PlJson.Arr(d, "customFields").Select(f => new PlFieldValue(PlJson.Long(f, "field")!.Value, PlJson.Str(f, "json") ?? "null")).ToArray(),
                PlJson.Arr(d, "notes").Select(n => new PlNote(PlJson.Long(n, "id") ?? 0, PlJson.Str(n, "text") ?? "", PlJson.Time(n, "created"), PlJson.Str(n, "user"))).ToArray(),
                (int)(PlJson.Long(d, "versions") ?? 1));
        }

        IReadOnlyDictionary<long, PlNamed> Names(string name)
            => PlJson.Arr(root, name).Select(n => new PlNamed(PlJson.Long(n, "id")!.Value, PlJson.Str(n, "name") ?? "", PlJson.Long(n, "parent"))).ToDictionary(n => n.Id);

        var fields = PlJson.Arr(root, "fields").Select(f => new PlCustomField(
            PlJson.Long(f, "id")!.Value,
            PlJson.Str(f, "name") ?? "",
            PlJson.Str(f, "dataType") ?? "string",
            f.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Object ? o.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal) : new Dictionary<string, string>(),
            PlJson.Str(f, "defaultCurrency"))).ToDictionary(f => f.Id);

        var views = new List<PlSavedView>();
        var members = new Dictionary<long, long[]>();
        foreach (var v in PlJson.Arr(root, "views"))
        {
            var id = PlJson.Long(v, "id")!.Value;
            views.Add(new PlSavedView(id, PlJson.Str(v, "name") ?? "", PlJson.Arr(v, "rules").Select(r => new PlRule((int)PlJson.Long(r, "type")!.Value, PlJson.Str(r, "value"))).ToList()));
            members[id] = PlJson.Longs(v, "members");
        }

        var details = new Dictionary<long, PlDetails>();
        foreach (var x in PlJson.Arr(root, "details"))
        {
            details[PlJson.Long(x, "id")!.Value] = new PlDetails(PlJson.Time(x, "modified")!.Value, PlJson.Long(x, "originalSize")!.Value, PlJson.Long(x, "archiveSize"), PlJson.Long(x, "contentBytes")!.Value, PlJson.Bool(x, "endsWithNewline") ?? false);
        }

        var catalog = new PlCatalog(
            documents,
            Names("tags"),
            Names("correspondents"),
            Names("documentTypes"),
            Names("storagePaths"),
            fields,
            views,
            members,
            PlJson.Arr(root, "withheld").Select(s => s.GetString() ?? "").ToArray(),
            PlJson.Arr(root, "leftOut").Select(s => s.GetString() ?? "").ToArray(),
            PlJson.Time(root, "readAt")!.Value,
            PlJson.Time(root, "wholeAt")!.Value);
        return (catalog, details);
    }

    private static void Number(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } n)
        {
            w.WriteNumber(name, n);
        }
    }

    private static void Text(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null)
        {
            w.WriteString(name, value);
        }
    }

    private static void Time(Utf8JsonWriter w, string name, DateTimeOffset? value)
    {
        if (value is { } t)
        {
            w.WriteString(name, t);
        }
    }

    private static void Strings(Utf8JsonWriter w, string name, IEnumerable<string> values)
    {
        w.WriteStartArray(name);
        foreach (var s in values)
        {
            w.WriteStringValue(s);
        }

        w.WriteEndArray();
    }
}
