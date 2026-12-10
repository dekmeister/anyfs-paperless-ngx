namespace AnyFS.Sources.Paperless;

/// <summary>
/// A saved view's filter rules as the document list's query parameters, by the table Paperless's own web app uses
/// (<c>src-ui/src/app/data/filter-rule-type.ts</c>): each rule type names a parameter; several rules of a type whose
/// parameter takes a list are joined with commas; a correspondent, document type or storage path rule with no value asks
/// for documents without one. A view whose rules this table does not know (a newer server's) is not shown.
/// </summary>
internal static class PlViews
{
    /// <param name="Parameter">The document list's query parameter.</param>
    /// <param name="Multi">Whether several rules of the type are joined into one comma-separated value.</param>
    /// <param name="IsNull">The parameter that asks for "none", for a rule with no value.</param>
    /// <param name="Default">The value of a rule given none (a yes/no rule).</param>
    private sealed record Rule(string Parameter, bool Multi = false, string? IsNull = null, string? Default = null);

    private static readonly IReadOnlyDictionary<int, Rule> Rules = new Dictionary<int, Rule>
    {
        [0] = new("title__icontains"),
        [1] = new("content__icontains"),
        [2] = new("archive_serial_number"),
        [3] = new("correspondent__id", IsNull: "correspondent__isnull"),
        [4] = new("document_type__id", IsNull: "document_type__isnull"),
        [5] = new("is_in_inbox", Default: "1"),
        [6] = new("tags__id__all", Multi: true),
        [7] = new("is_tagged", Default: "1"),
        [8] = new("created__date__lt"),
        [9] = new("created__date__gt"),
        [10] = new("created__year"),
        [11] = new("created__month"),
        [12] = new("created__day"),
        [13] = new("added__date__lt"),
        [14] = new("added__date__gt"),
        [15] = new("modified__date__lt"),
        [16] = new("modified__date__gt"),
        [17] = new("tags__id__none", Multi: true),
        [18] = new("archive_serial_number__isnull"),
        [19] = new("title_content"),
        [20] = new("query"),
        [21] = new("more_like_id"),
        [22] = new("tags__id__in", Multi: true),
        [23] = new("archive_serial_number__gt"),
        [24] = new("archive_serial_number__lt"),
        [25] = new("storage_path__id", IsNull: "storage_path__isnull"),
        [26] = new("correspondent__id__in", Multi: true),
        [27] = new("correspondent__id__none", Multi: true),
        [28] = new("document_type__id__in", Multi: true),
        [29] = new("document_type__id__none", Multi: true),
        [30] = new("storage_path__id__in", Multi: true),
        [31] = new("storage_path__id__none", Multi: true),
        [32] = new("owner__id"),
        [33] = new("owner__id__in", Multi: true),
        [34] = new("owner__isnull"),
        [35] = new("owner__id__none", Multi: true),
        [36] = new("custom_fields__icontains"),
        [37] = new("shared_by__id", Multi: true),
        [38] = new("custom_fields__id__all", Multi: true),
        [39] = new("custom_fields__id__in", Multi: true),
        [40] = new("custom_fields__id__none", Multi: true),
        [41] = new("has_custom_fields", Default: "1"),
        [42] = new("custom_field_query"),
        [43] = new("created__date__lte"),
        [44] = new("created__date__gte"),
        [45] = new("added__date__lte"),
        [46] = new("added__date__gte"),
        [47] = new("mime_type"),
        [48] = new("title_search"),
        [49] = new("text"),
        [50] = new("has_duplicates", Default: "1"),
    };

    /// <summary>
    /// The query string (escaped, without paging) that lists what the view shows, or null with why not: a rule type the
    /// table does not know.
    /// </summary>
    public static string? Query(IReadOnlyList<PlRule> rules, out string? why)
    {
        why = null;
        var parameters = new List<(string Name, string Value)>();
        foreach (var group in rules.GroupBy(r => r.Type).OrderBy(g => g.Key))
        {
            if (!Rules.TryGetValue(group.Key, out var rule))
            {
                why = $"it uses a filter rule this plugin does not know (rule type {group.Key})";
                return null;
            }

            var values = group.Select(r => string.IsNullOrEmpty(r.Value) || r.Value == "null" ? null : r.Value).ToList();
            if (rule.Multi)
            {
                var given = values.OfType<string>().ToList();
                if (given.Count > 0)
                {
                    parameters.Add((rule.Parameter, string.Join(',', given)));
                }

                continue;
            }

            foreach (var value in values)
            {
                if (value is not null)
                {
                    parameters.Add((rule.Parameter, value));
                }
                else if (rule.IsNull is { } isNull)
                {
                    parameters.Add((isNull, "1"));
                }
                else if (rule.Default is { } byDefault)
                {
                    parameters.Add((rule.Parameter, byDefault));
                }
            }
        }

        return string.Join('&', parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));
    }
}
