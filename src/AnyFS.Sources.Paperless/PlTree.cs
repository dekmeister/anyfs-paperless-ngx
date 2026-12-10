using System.Globalization;
using AnyFS.Sdk;

namespace AnyFS.Sources.Paperless;

/// <summary>What a child of a folder is.</summary>
internal enum PlKind
{
    /// <summary>A folder of the tree: a way in, a year, a tag, a correspondent, a type, a view.</summary>
    Folder,

    /// <summary>A document's folder.</summary>
    Document,

    /// <summary>The root's <c>Paperless.md</c>.</summary>
    Info,
}

/// <summary>A child of one of the tree's folders, by the name it has there.</summary>
internal sealed record PlChild(string Name, PlKind Kind, long Id = 0);

/// <summary>A folder of the tree: its children in order, and by name in either case.</summary>
internal sealed class PlListing
{
    private readonly Dictionary<string, PlChild> _byName = new(StringComparer.OrdinalIgnoreCase);

    public List<PlChild> Children { get; } = [];

    public PlChild? Find(string name) => _byName.GetValueOrDefault(name);

    public void Add(PlChild child)
    {
        if (_byName.TryAdd(child.Name, child))
        {
            Children.Add(child);
        }
    }
}

/// <summary>A file of a document's folder.</summary>
internal enum PlFileKind
{
    Original,
    Archive,
    Text,
    Markdown,
}

/// <summary>
/// The tree above the documents' folders (spec §3), made from a catalog at once and in memory: no folder of it costs a
/// request. A document's folder is one child here wherever it appears; what is in it is the source's (its sizes need the
/// document's details).
/// </summary>
internal sealed class PlTree
{
    private readonly Dictionary<string, PlListing> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, string> _documentNames = new();

    private PlTree(PlCatalog catalog, PaperlessSettings settings)
    {
        Catalog = catalog;
        Settings = settings;
    }

    public PlCatalog Catalog { get; }

    public PaperlessSettings Settings { get; }

    /// <summary>The ways in shown at the root, in order.</summary>
    public List<string> Shown { get; } = [];

    /// <summary>How many folders and files the whole tree has, the documents' folders and their files among them, under every way in.</summary>
    public (long Files, long Folders) Count { get; private set; }

    /// <summary>The folder at a canonical path, or null where it is none of the tree's own (a document's folder is not).</summary>
    public PlListing? Folder(string path) => _folders.GetValueOrDefault(path);

    /// <summary>A document's folder's name, the same wherever it is.</summary>
    public string DocumentName(long id) => _documentNames[id];

    /// <summary>The files a document's folder holds, by name, as the settings show them.</summary>
    public IReadOnlyList<(string Name, PlFileKind Kind)> Files(PlDocument d)
    {
        var files = new List<(string, PlFileKind)> { (PlDocuments.OriginalName(d), PlFileKind.Original) };
        if (Settings.ArchiveVersion && d.HasArchive)
        {
            files.Add((PlDocuments.ArchiveFile, PlFileKind.Archive));
        }

        if (Settings.Text)
        {
            files.Add((PlDocuments.TextFile, PlFileKind.Text));
        }

        files.Add((PlDocuments.MarkdownFile, PlFileKind.Markdown));
        return files;
    }

    public static PlTree Build(PlCatalog catalog, PaperlessSettings settings)
    {
        var tree = new PlTree(catalog, settings);
        tree.Make();
        return tree;
    }

    private void Make()
    {
        var c = Catalog;
        foreach (var d in c.Documents.Values)
        {
            _documentNames[d.Id] = PlDocuments.FolderName(d);
        }

        var root = new PlListing();
        _folders[""] = root;
        root.Add(new PlChild(PlDocuments.InfoFile, PlKind.Info));

        Way(PlDocuments.AllFolder, all =>
        {
            foreach (var year in c.Documents.Values.GroupBy(d => d.Created.Year).OrderByDescending(g => g.Key))
            {
                var name = year.Key.ToString(CultureInfo.InvariantCulture);
                all.Add(new PlChild(name, PlKind.Folder));
                Documents($"{PlDocuments.AllFolder}/{name}", year);
            }
        });

        if (Settings.ByTag && !c.IsWithheld(PlCatalog.TagsPart))
        {
            Way(PlDocuments.ByTagFolder, top =>
            {
                var tagged = new Dictionary<long, List<PlDocument>>();
                foreach (var d in c.Documents.Values)
                {
                    foreach (var t in d.Tags.Distinct())
                    {
                        if (!tagged.TryGetValue(t, out var list))
                        {
                            tagged[t] = list = [];
                        }

                        list.Add(d);
                    }
                }

                var parents = PlDocuments.Parents(c);
                var children = c.Tags.Values.Where(t => parents[t.Id] is not null).ToLookup(t => parents[t.Id]!.Value);

                void Place(PlListing folder, string path, IEnumerable<PlNamed> tags, IReadOnlyCollection<string> taken)
                {
                    var ordered = tags.OrderBy(t => t.Id).ToList();
                    var names = SafeNames.Unique(ordered.Select(t => SafeNames.Title(t.Name, PlDocuments.MaxTitle)).ToList(), taken, n => SafeNames.Safe(n, trim: true));
                    for (var i = 0; i < ordered.Count; i++)
                    {
                        var tag = ordered[i];
                        var here = $"{path}/{names[i]}";
                        folder.Add(new PlChild(names[i], PlKind.Folder, tag.Id));
                        var documents = tagged.GetValueOrDefault(tag.Id) ?? [];
                        var listing = Documents(here, documents);
                        Place(listing, here, children[tag.Id], documents.Select(d => _documentNames[d.Id]).ToList());
                    }
                }

                Place(top, PlDocuments.ByTagFolder, c.Tags.Values.Where(t => parents[t.Id] is null), []);
            });
        }

        if (Settings.ByCorrespondent && !c.IsWithheld(PlCatalog.CorrespondentsPart))
        {
            Way(PlDocuments.ByCorrespondentFolder, top => Grouped(top, PlDocuments.ByCorrespondentFolder, c.Correspondents, d => d.Correspondent));
        }

        if (Settings.ByDocumentType && !c.IsWithheld(PlCatalog.DocumentTypesPart))
        {
            Way(PlDocuments.ByDocumentTypeFolder, top => Grouped(top, PlDocuments.ByDocumentTypeFolder, c.DocumentTypes, d => d.DocumentType));
        }

        if (Settings.SavedViews && !c.IsWithheld(PlCatalog.ViewsPart))
        {
            Way(PlDocuments.SavedViewsFolder, top =>
            {
                var names = SafeNames.Unique(c.Views.Select(v => SafeNames.Title(v.Name, PlDocuments.MaxTitle)).ToList(), null, n => SafeNames.Safe(n, trim: true));
                for (var i = 0; i < c.Views.Count; i++)
                {
                    top.Add(new PlChild(names[i], PlKind.Folder, c.Views[i].Id));
                    var members = (c.ViewMembers.GetValueOrDefault(c.Views[i].Id) ?? []).Select(id => c.Documents.GetValueOrDefault(id)).OfType<PlDocument>();
                    Documents($"{PlDocuments.SavedViewsFolder}/{names[i]}", members);
                }
            });
        }

        // the count: every folder but the root, every document's folder and its files wherever it appears, Paperless.md
        long files = 1, folders = _folders.Count - 1;
        foreach (var listing in _folders.Values)
        {
            foreach (var child in listing.Children)
            {
                if (child.Kind == PlKind.Document)
                {
                    folders++;
                    files += Files(c.Documents[child.Id]).Count;
                }
            }
        }

        Count = (files, folders);

        void Way(string name, Action<PlListing> fill)
        {
            root.Add(new PlChild(name, PlKind.Folder));
            Shown.Add(name);
            var listing = new PlListing();
            _folders[name] = listing;
            fill(listing);
        }
    }

    /// <summary>A folder per correspondent or type, each holding its documents.</summary>
    private void Grouped(PlListing top, string path, IReadOnlyDictionary<long, PlNamed> names, Func<PlDocument, long?> of)
    {
        var byId = Catalog.Documents.Values.Where(d => of(d) is not null).ToLookup(d => of(d)!.Value);
        var ordered = names.Values.OrderBy(n => n.Id).ToList();
        var unique = SafeNames.Unique(ordered.Select(n => SafeNames.Title(n.Name, PlDocuments.MaxTitle)).ToList(), null, n => SafeNames.Safe(n, trim: true));
        for (var i = 0; i < ordered.Count; i++)
        {
            top.Add(new PlChild(unique[i], PlKind.Folder, ordered[i].Id));
            Documents($"{path}/{unique[i]}", byId[ordered[i].Id]);
        }
    }

    /// <summary>A folder holding documents' folders, newest first.</summary>
    private PlListing Documents(string path, IEnumerable<PlDocument> documents)
    {
        var listing = new PlListing();
        foreach (var d in documents.OrderByDescending(d => d.Created).ThenByDescending(d => d.Id))
        {
            listing.Add(new PlChild(_documentNames[d.Id], PlKind.Document, d.Id));
        }

        _folders[path] = listing;
        return listing;
    }
}
