# AnyFS Paperless-ngx source (plugin): specification

Status: **approved 10-Dec-2026; built (phase 2)**. Decisions are recorded in §12; where the build departs from the draft it says "Changed in phase 2".

A third-party AnyFS source plugin that shows one Paperless-ngx server's documents as files. It is read-only and works
through the REST API, signing in with an API token. It is set up like `anyfs-wordpress`: same repository layout, it
builds against an AnyFS checkout beside it, and it uses the same README shape and test setup. It is written against
`AnyFS.Sdk` alone so it can move into AnyFS as a built-in source. Its structure and Markdown follow the Confluence source.

Facts below about the API come from the OpenAPI schema both servers publish anonymously at `/api/schema/` (both report
`6.0.0 (10)`, i.e. REST API version 10, and the two schemas are byte-identical). Where something could not be confirmed
without a token it is marked **verify**, to be settled against the library instance at the start of phase 2.

## 1. Identity and repository

| | |
|---|---|
| Type id | `paperless` (stable; stored in `sources.json`; what a built-in would use) |
| Display name | Paperless-ngx |
| Type folder | `paperless` |
| Namespace / assembly | `AnyFS.Sources.Paperless` / `AnyFS.Sources.Paperless.dll` |
| Repository | `anyfs-paperless/` (remote `dekmeister/anyfs-paperless-ngx`), beside `AnyFS/` |

Layout, copied from `anyfs-wordpress`:

```
anyfs-paperless.slnx
Directory.Build.props            same as wordpress: net10.0, warnings as errors, AnyFSRoot → ../AnyFS/
Directory.Build.targets          the "no AnyFS checkout at …" error
global.json  .gitignore  LICENSE  README.md
docs/spec.md                     this file
src/AnyFS.Sources.Paperless/     the plugin (EnableDynamicLoading; SDK referenced Private=false, ExcludeAssets=runtime)
tests/AnyFS.Sources.Paperless.Tests/   MSTest; AnyFS.Sdk.Testing; fixtures/ of API responses
```

Planned source files, named like Confluence's and WordPress's:

| File | Holds |
|---|---|
| `PaperlessPlugin.cs` | `ISourcePlugin`, `IValidatable`, `ITestable`; `SuggestName` (the host), `NormaliseSettings` (address tidied) |
| `PaperlessSettings.cs` | the settings (§2) |
| `PaperlessSource.cs` | `SourceBase`, `ICountable`: start-up, resolve, list, open, walks |
| `PlApi.cs` | HTTP: token, version header, paging, retries, the GET/HEAD-only guard |
| `PlModels.cs` | documents, tags, correspondents, types, storage paths, custom fields, saved views, notes, as parsed |
| `PlIndex.cs` | the document index and its incremental refresh (§6) |
| `PlTree.cs` | the folder nodes (root, All, years, the "By" folders, tag tree, saved views, a document) |
| `PlDocuments.cs` | names (§4) and the Markdown (§5) |
| `PlViews.cs` | saved-view filter rules → query parameters |
| `Bounded.cs`, `Refreshing.cs` | as in wordpress, if still needed |

Notes on moving it into AnyFS later: the same notes as wordpress's README section. A built-in would use
`AnyFS.Sources.Common` (`RequestCache`, `RequestPace`, `SessionHttp`) where the plugin has small copies of its own.
The trimmed host carries neither `Parallel` nor `System.Net.Security`, so the plugin uses `HttpClientHandler` and
`Bounded`, as wordpress does.

## 2. Settings

One source per Paperless server. Two such servers might be `https://paperless.example.com` (personal) and
`https://library.example.com` (library). These are the `PAPERLESS_URL` values in their compose and env files; both might sit
behind Caddy and publish no port. No address or token goes into the repository: tests read theirs from the environment.

| Setting | Kind | Default | Notes |
|---|---|---|---|
| Address | text, `Primary`, required | | `https://paperless.example.com`. Tidied: https:// added, query and fragment removed, a pasted `/api/…` or `/documents/…` cut back to the root, a sub-path install (`/paperless/`) kept, ending in `/`. |
| API token | `Secret`, required | | From Paperless → My Profile → API Auth Token. Sent as `Authorization: Token …`. Kept in AnyFS's secret store, never in `sources.json`. |
| Archive version | bool | on | Shows `archive.pdf` where Paperless made one. |
| Text | bool | on | Shows `content.txt`. |
| By tag / By correspondent / By document type | bool ×3 | on | Each way in can be turned off. |
| Saved views | bool | on | |
| *Advanced* | | | |
| Use Paperless's answers for (seconds) | int 0–86400 | 60 | How long an answer (a document's text, its sizes) is used before it is asked for again, outside the walks. |
| Keep folder listings (`KeptListings.KeepSetting`) | bool | on | Same name and meaning as Confluence's. |
| Walk every folder every (minutes) (`KeptListings.WalkSetting`) | int | 10 | A walk is the incremental refresh (§6). It costs a handful of requests on a quiet server, so it can run more often than Confluence's 30. |
| Requests at a time | int 1–16 | 4 | Low by default: the library host has had memory trouble under load, and a document's `content` can be megabytes. |
| Trust any certificate | bool | off | As wordpress. |

Validation: the address must be http(s); the token must be non-empty; the numbers must be in range. **Test** button: one
`GET /api/documents/?page_size=1&fields=id`, then `GET /api/profile/`. It reports e.g. "Signed in to
library.example.com (Paperless-ngx 3.0.5, API 10) as `<user>`: 8,000 documents visible to this account." The version
comes from the `X-Version` / `X-Api-Version` response headers.

`SuggestName`: the host (`library.example.com`).

## 3. Layout

```
Paperless.md                                   the server, its version, the account, what is shown and what is left out
All/2026/2026-03-14 Invoice March (1234)/      every document, by the year it was created
    scan_0001.pdf                              the original, as uploaded (its real extension)
    archive.pdf                                the archived PDF/A, where Paperless made one
    content.txt                                Paperless's extracted/OCR text, verbatim
    document.md                                metadata, notes, then the text (§5)
By tag/Electronics/                            documents tagged Electronics …
By tag/Electronics/Datasheets/                 … and a folder per child tag (§3.1)
By correspondent/IEEE/<document folder>/
By document type/standard/<document folder>/
Saved views/Recently added/<document folder>/
```

- A document's folder has **the same name and the same four files, byte for byte, everywhere it appears**. Nothing in a
  document's files depends on the path it was reached by. That rules out relative links between documents (§5).
- The "By" folders and Saved views are flat: one folder per tag, correspondent, type or view, holding document folders
  directly (see Q4 on splitting big ones by year). Documents with no correspondent or type appear only under `All/`
  (Q5).
- Folder times: a document folder's modified time is the document's `modified` and its created time is `added`. Its files
  carry the same times. Year and "By" folders carry none.
- The trash is not shown. Deleted documents disappear (§6.4).

### 3.1 Nested tags (proposal)

Paperless 2.19+ tags may have a `parent` (the schema has `parent` and `children`; `/api/tags/?is_root=true` lists the
top level). Adding a child tag also adds its ancestors to the document, so a parent tag's documents include its
children's documents.

Proposal: mirror the tree, as the Paperless sidebar does.

```
By tag/Electronics/                             every document tagged Electronics (so also those tagged Datasheets)
By tag/Electronics/Datasheets/                  the child tag: a folder inside its parent, beside the documents
By tag/Electronics/Datasheets/2024-05-01 LM317 (88)/
```

- A child tag appears **only** inside its parent, not also at the top of `By tag/`.
- A document folder's name always starts `yyyy-MM-dd ` and ends ` (id)` (§4), so a child tag's folder rarely collides
  with one. Where it does (a tag named like a document), the document keeps its name and the tag folder is numbered.
- Where a child tag's parent is not visible to the account, the child shows at the top level.
- A parent cycle, which a broken database could hold, is cut at the first repeat, and the tag shows at the top level.
- In `document.md` a nested tag is written by its path: `Electronics › Datasheets`.

The alternatives were a flat `By tag/` with path names (`Electronics › Datasheets/`), or the children in a `Tags/`
subfolder of the parent. Nesting matches what you see in Paperless, and the "parent holds its children's documents"
rule comes free from Paperless's own auto-assignment.

## 4. Naming

Built on the SDK's `SafeNames`, as Confluence's `AtlassianNames` is.

**Document folder:** `<created yyyy-MM-dd> <title> (<id>)`, e.g. `2026-03-14 Invoice March (1234)`.

- The id makes the name unique within any folder with no numbering. It is the same in every way in, survives a
  duplicate title, and lets an open go straight to the document by id (no parent listing needed). See Q1.
- The title is put on one line (`SafeNames.Title`) and cut at 100 characters with an ellipsis, as Confluence cuts page
  titles. That leaves room under Windows' 260-character path limit for `By tag/<parent>/<child>/<folder>/<file>`.
- Windows-invalid characters (`\ / : * ? " < > |` and control characters) become `_`. A trailing dot or space and a
  reserved device name (`CON`, `NUL`, …) are mended (`SafeNames.Safe(trim: true)`).
- An empty title becomes the original file's name without its extension, else `Untitled`.

**Tag, correspondent, type and saved-view folders:** the name, made safe and cut the same way. Paperless keeps names
unique per owner, so two users' tags may share a name. Twins (case-insensitive, after making safe) are numbered
`Name (2)` in id order (`SafeNames.Unique`), so the numbering is stable between reads.

**Files in a document folder:** `archive.pdf`, `content.txt` and `document.md` are fixed (reserved). The original takes
its uploaded name (`original_file_name`), made safe. Where that is missing or has no extension, the name is
`original.<ext>`, with the extension taken from `mime_type`. Where the uploaded name collides with a reserved one (someone
uploaded `archive.pdf`), the original is numbered: `archive (2).pdf`. See Q2.

The plugin is case-insensitive (`CaseInsensitive: true`), as wordpress and Confluence are.

## 5. document.md

The same shape as AnyFS's other sources: the web address on the first line, a title, `**Label:** value` lines with hard
breaks, a rule, then sections. UTF-8 without a BOM, `\n` line ends, one `\n` at the end. Labels with no value are left
out. Dates are written as Confluence writes them: a day is `Fri 14 Mar 2026`, and a time is
`Fri 14 Mar 2026 10:30 (UTC+11:00)` in this computer's time zone.

```markdown
https://library.example.com/documents/1234/details

# Invoice March

**Created:** Fri 14 Mar 2026  
**Added:** Sat 15 Mar 2026 09:12 (UTC+11:00)  
**Modified:** Mon 17 Mar 2026 18:40 (UTC+11:00)  
**Correspondent:** Acme Pty Ltd  
**Document type:** Invoice  
**Tags:** Finance, Finance › 2026, inbox  
**Storage path:** Finance/Invoices  
**Amount:** AUD 1,234.50  
**Paid:** Yes  
**Related:** Purchase order 17 (https://library.example.com/documents/17/details)  
**ASN:** 431  
**Original file:** scan_0001.pdf (application/pdf, 3 pages)  

---

## Notes

### Declan, Tue 18 Mar 2026 08:00 (UTC+11:00)

Paid by card; receipt in the shoebox.

## Content

<the document's content, verbatim>
```

- **Order** as you asked: title, created, added, modified, correspondent, document type, tags, storage path, custom
  fields, ASN, notes, content. One line about the original file is added after ASN.
- **Created** is a day: from API v9 it is a date. On older servers it is a datetime, which is shown as its day.
- **Tags** are in Paperless's name order, nested ones by path. Tags the account cannot see are left out.
- **Storage path** shows the storage path's name. Its template (`{{ created_year }}/…`) is not shown.
- **Custom fields** get one `**Name:** value` line each, in field-id order, formatted by type:
  - string, url, integer, float: as given; longtext put on one line.
  - date: as a day.
  - boolean: Yes/No.
  - monetary: `AUD 1,234.50` from Paperless's `AUD1234.50`.
  - select: the option's label. From API v7 options are `{id, label}`; before that, an index into a list of strings.
  - documentlink: each linked document's title with its **web address**, never a relative path, because relative paths
    would differ by where the file was reached (§3).
  - A field with no value is left out.
- **Notes** are oldest first, each with an `### author, time` heading. If there are no notes, the section is left out.
- **Content** is Paperless's `content`, verbatim, under `## Content`. It is not escaped or fenced: OCR text read as
  Markdown is still readable, and an AI tool gets it as-is. See Q6.
- `Paperless.md` (root) is in the same shape. It holds the address and the server's version and API version, the
  account, and the number of documents visible. It also lists anything left out and why: a way in the token's user
  may not read, or a saved view using a rule this plugin does not know. It holds no times or counts that change between
  walks, other than the document count.
- `PlDocuments.Format` (an int, like `ConfluenceDocuments.Format`) is bumped whenever file contents or names change
  shape. It is part of the saved listings' key, so stale sizes are never read back.

## 6. Reading, caching and incremental refresh

### 6.1 Principle

Everything above a document folder is made from an in-memory **document index**, with no request per document. Only a
document folder's own listing needs per-document data (exact sizes). That data is fetched once per document version and
shared by every path the document appears under.

### 6.2 The index

- The index holds one row per document, with these fields: `id, title, created, modified, added, correspondent,
  document_type, storage_path, tags, archive_serial_number, original_file_name, archived_file_name, mime_type,
  page_count, custom_fields, notes, owner`. It is read with `?fields=…`, which leaves out `content`, the field that
  makes document lists heavy.
- **Taxonomies** are read whole each walk, one request each with `page_size=100000` (Paperless's maximum page size):
  tags, correspondents, document types, storage paths, custom fields and saved views. That is six small requests.
- **Saved-view membership:** one request per view (§6.6), with `fields=id`.
- The index and the per-document details (§6.3) are saved in the source's state folder (`index.json.gz`). Rows are about
  0.5 KB each, so 8,000 documents take a few MB. A restart then goes straight to an incremental refresh. The save is
  keyed by server, account, API version and `Format`. If the key doesn't match, the index is read afresh.
- The first read, with nothing saved: `?ordering=id&fields=…&page_size=500`, pages fetched `Requests at a time` at once.
  That is about 17 requests for the library's 8,000 documents.

### 6.3 Per-document details

A document folder's listing needs three exact sizes:

| Size | From | Requests |
|---|---|---|
| `content.txt` and `document.md` | `GET /api/documents/{id}/?fields=id,modified,content`, kept as UTF-8 byte length (`document.md` = its header's length + the content's) | 1, or 1 per 25 documents when batched with `id__in` in a walk |
| original | `HEAD /api/documents/{id}/download/?original=true`, `Content-Length` (sent with `Accept-Encoding: identity` so Caddy cannot compress it away) | 1 |
| archive | `HEAD /api/documents/{id}/download/` where `archived_file_name` is set | 0–1 |

- **Verify (live):** that the HEADs carry `Content-Length` through Caddy and granian (the recorder writes `head.txt`). The fallback, built and tested, is
  `GET /api/documents/{id}/metadata/` (`original_size`, `archive_size`). That costs one request instead of two, but
  makes the server open each PDF to read its embedded metadata, so it is the fallback, not the first choice.
- Details are held per **(id, modified)**. In Paperless `modified` is `auto_now`, so any save moves it: new text,
  reprocessing, a metadata edit. Changed details are fetched again only when `modified` moves.
- Opening a document folder for the first time costs up to 3 requests. Opening the same document under another way in
  costs nothing.
- Without "Count files on start", details are fetched lazily, as document folders are opened. Their count comes from the
  index (§6.7), so no walk through all documents is needed.

### 6.4 Incremental refresh (each walk)

The walks of `KeptListings` drive the refresh. The walk asks the root folder for its stamp (`StampOf("")`), and
answering that question is the refresh:

1. `GET /api/documents/?ordering=-modified&modified__gt=<newest held − 2 minutes>&fields=…&page_size=100`: the
   documents changed since, the 2 minutes being slack for clocks and transactions. On a quiet server this is a single
   request with no rows.
2. **Deletions and visibility:** `GET /api/documents/?ordering=id&fields=id&page_size=100000`, every id the account can
   see, in one request. Held ids missing from it are gone: deleted (moved to the trash), or no longer shared with the
   account. Ids in it that the index doesn't hold (restored from the trash, or newly shared, neither of which moves
   `modified`) are fetched with `id__in`. *Changed in phase 2:* the draft used the `all` field of list responses, but
   Paperless's API changelog deprecates `all` in v10 and plans to remove it.
3. The six taxonomies are read again (a tag rename doesn't move any document's `modified`).
4. Saved-view memberships are read again. Views with relative dates ("added in the last 7 days") change without
   anything being edited.

The stamp is a hash of the documents' (id, modified) pairs, the taxonomies, the view memberships and what is left out.
If the stamp holds, the walk keeps every listing as it is. If it moved, the walk lists the folders held again (the walks
are started with `StartWalksOfHeld`, so only folders someone has opened). This is done from the index in memory, without
requests, apart from details for documents whose `modified` moved. *Changed in phase 2:* the draft had `ChangesOf`
return exactly the affected listings. Listing the held folders from memory gives the same result with much less code. If
it is ever measured to be slow, `ChangesOf` can be added then. Once a day the index is read whole again as a backstop
(`PlIndex.ReadWholeEvery`).

Costs, using the library (8,000 documents) as the example:

| Event | Requests |
|---|---|
| Quiet walk (every 10 min) | 2 + 6 + one per saved view |
| First ever start | ~17 index pages + 6 + views; no per-document requests |
| Opening a document folder first time | ≤ 3 |
| Reading every document folder (a tool grepping the whole mount) | ~8,000/25 content pages + one or two HEADs per document, once; later only what changed |

### 6.5 Opening files

- **Original and archive:** `GET …/download/?original=true` or `GET …/download/`, streamed into `SpoolCache` (Paperless
  doesn't promise Range support), as wordpress reads media.
- **`content.txt` and `document.md`:** made in memory (`MemoryFile`) from a fresh `GET …/?fields=id,modified,content`.
  The result is held in a size-capped cache by (id, modified), so the same document read through five paths costs one
  request.
- **Changed since listing:** if the `modified` fetched at open differs from the one listed, the file is served as it is
  now, with its new length, and the index is marked stale so the next walk fixes the listings. **Gone since listing:**
  a 404 at open gives `NotFound`, and the document is dropped from the index at once.

### 6.6 Saved views

`/api/saved_views/` lists the views the account owns or has been given view permission on. Each view's `filter_rules`
are translated into document-list query parameters with the same table the Paperless web UI uses (rule 0 → `title__icontains`, 3 →
`correspondent__id`, 6 → `tags__id__all`, 20 → `query`, and so on for the 51 rule types in API 10). Several rules of one
type are joined with commas where the parameter takes a list. A view's sort order and page size are ignored: its folder
holds every matching document. A view using a rule type the plugin does not know (from a newer server) is left out, and
`Paperless.md` names it with the reason. Full-text rules (`query`, `more_like_id`) depend on Paperless's search index.
If that index is damaged, those views show what Paperless would show, which can be wrong; the plugin can't detect this.

### 6.7 Counting

The plugin implements `ICountable`. The count is computed from the index, with no requests: the folders, and the files
in each document folder (2 to 4) across every way in. The result is `Complete`. A "Count files on start" walk does
**not** read every document's details. A separate advanced setting, "Read every document's sizes in the background"
(off by default), is an option if you want every folder to open instantly (Q7).

## 7. Permissions

- The plugin sees what the token's user sees. Documents the user cannot view are absent from lists and from `all`, so
  they never appear anywhere. No placeholder, no count. `Paperless.md` says the counts are "visible to this account".
- Objects the user cannot see: a document may reference a tag, correspondent, type or storage path that the account's
  lists don't return (**verify** whether Paperless returns such ids). An unseen tag is left out of the Tags line and gets
  no folder. An unseen correspondent, type or storage path is written as `(not visible to this account)` in
  `document.md`, and the document appears under `All/` only for that way in.
- Notes require Paperless's note permission. Without it the list gives none, and there is no Notes section.
- A 403 on a whole endpoint (e.g. saved views or custom fields refused) leaves that part out at start, as wordpress
  leaves out sections, and `Paperless.md` says so. A 403 on `/api/documents/` fails the source permanently ("this
  account may not view documents").
- **The plugin only reads.** `PlApi`'s handler refuses any method but GET and HEAD before anything is sent (an
  `InvalidOperationException`), so a bug cannot write, re-tag or reprocess. There's a test for it. `Capabilities` say
  `CanWrite: false`.
- Recommendation (not enforced): give the plugin a token from a Paperless user that has only view permissions, so the
  token itself cannot change anything either.

## 8. API versions

- Paperless versions its API through the `Accept` header (`application/json; version=N`). It answers with
  `X-Api-Version` (the newest it supports) and `X-Version` (the Paperless release). Without a version header Paperless
  answers in an old default version, so the plugin always sends one.
- The plugin asks for **10**, the version it is written and tested against. If a server answers 406 (its newest is
  older), the plugin steps down to the newest one the server says it has, but no lower than **9**. Paperless's API
  changelog says 9 and 10 are the versions it now supports, and 9 is the one that made `created` a date. A server with
  neither fails to start, permanently: "Paperless-ngx x.y is older than it supports".
- Differences handled:
  - `created`: a datetime before v9 (read as the day written, in case a server's v9 answers still carry one), a date from v9.
  - Select-field options: `{id, label}` from v7; plain strings by index before that, read too.
  - Note users: an object from v8.
  - Optional fields read leniently: tag `parent`/`children` (2.19+), `page_count`, `mime_type`, `versions` /
    `root_document` (3.x document versions).
- Document versions (3.x): the folder shows the current version, which is what `/download/` serves. `document.md` gets a
  `**Versions:** 3` line when there is more than one. Earlier versions are not shown (Q8). **Verify** that version
  children don't appear as documents of their own in the list.
- Unknown JSON fields are ignored. A missing field the plugin needs is a clear error naming it, not a crash.

## 9. Errors and health

| Condition | Result |
|---|---|
| Address not http(s), token empty | Validation message. Start fails permanently. |
| 401, or an HTML login page / 302 to `/accounts/login/` (an SSO proxy in front) | Permanent: "The token was refused" / "<host> answered with a sign-in page, not the API". |
| 403 on documents | Permanent (§7). 403 elsewhere: that part left out. |
| DNS, connection, TLS, 5xx at start | Not permanent; the host retries with backoff. |
| 429 / 503 with `Retry-After` | Waits as told (`UpstreamPatience.ThrowIfOutlasted` first), then retries up to 3 times. |
| 5xx / timeout in a walk | The walk keeps the old listings, the source is held Degraded ("refresh failed: …"), and it tries again next walk. |
| 5xx / timeout on a person's open | `Unavailable`. The health of each call follows `HealthFollowsCalls = false`, as wordpress does. |
| 404 on a document | `NotFound`; the document is dropped from the index (§6.5). |
| Malformed JSON | `Unavailable` with the endpoint named; logged at warning. |

Every request goes through `UpstreamRequestsHandler.Around(…, Context.UpstreamWatcher)`, so the Operations tab shows it.
The token is in a header, never in a URL, so it cannot appear in logs or the Operations tab.

## 10. Tests

### 10.1 Unit tests (offline)

`FakePaperless`, an `HttpMessageHandler` like `FakeWordPress`, answers from JSON fixtures in API-10 shape. It supports
paging (`count`, `next`, `all`), `fields=`, `ordering`, `modified__gt`, `id__in`, the filters saved views use, HEAD and
GET downloads, version negotiation, and switches for 401, 403-per-endpoint, 429 and 5xx. It records every request.

The fixtures follow the **structure** recorded from the library instance, with **synthetic values**. No real document
titles, text or names go into the repository (Q9).

Tests:

- **Contract:** `SourceContractTests` on a `document.md`, an original, and a `content.txt`.
- **Layout:** the root folders; turning each setting off removes its folder and file; `All/<year>`; the same document
  under all its ways in has identical names and bytes.
- **Naming:** duplicate titles on the same day; a 300-character title; `a/b:c*?.` and trailing dots; `CON`; an empty
  title; twin tag names differing in case; an original named `archive.pdf`; an original with no extension (from
  `mime_type`).
- **Nested tags:** a three-level tree; a child whose parent is invisible; a cycle; a child tag named like a document
  folder.
- **Markdown:** golden files for a full document and a bare one; every custom field type, including legacy select
  options; notes order; a time-zone-pinned rendering.
- **Saved views:** rule translation for each supported rule type; several rules of one type joined; an unknown rule
  type left out and reported.
- **Incremental:** a quiet walk makes exactly the expected requests (1 + 6 + views); an edit shows after one walk; a
  deletion shows (via `all`, and via the fallback sweep); a restored document reappears; a tag rename renames folders
  and changes `document.md`'s size; details are fetched once per (id, modified) across ways in.
- **Persistence:** stop and start; folders answer before any request; the next walk is incremental.
- **Open:** a size changed since listing; 404 since listing.
- **Errors:** each row of §9.
- **Read-only guard:** a non-GET/HEAD request through `PlApi` throws before reaching the handler.
- **Versions:** a v9 server (datetime `created`, string select options); a refusal of version 10 negotiated down; a
  server below the minimum refused.

### 10.2 Live tests (against the library instance)

`PAPERLESS_LIVE_URL=https://library.example.com PAPERLESS_LIVE_TOKEN=… dotnet test --filter PaperlessLiveTests`, with
`PAPERLESS_LIVE_EXPORT=dir` to copy what was read out. The test is Inconclusive when the variables are unset. The token
is read from the environment only; it is never written to a file or a log.

They don't depend on the instance's exact contents:

- The source starts. The root has `Paperless.md`, `All/` and each enabled way in.
- The number of document folders under `All/` equals the API's `count` for documents.
- A sample of documents is checked: the 10 newest, plus 15 chosen at random by a seed that is logged. For each:
  - every file reads exactly its listed length;
  - `content.txt` equals the API's `content`;
  - `document.md` starts with the document's web address and has the title line;
  - the folder appears under each of its tags', its correspondent's and its type's folders, with the same name.
- One walk after start makes no per-document requests when nothing changed. This is checked from the recorded request
  log, with a tolerance in case someone edits the library during the run.
- **Every request in the log is GET or HEAD.** It is asserted, not assumed.
- Paced: at most `Requests at a time` (4), and no full walk of all 8,000 documents' details.

No live tests run against the personal instance.

## 11. Known limits (planned)

- Read-only. No upload, edit or re-tag; that is by design.
- No thumbnails or previews; no share links; no document history; no earlier document versions.
- `content.txt` is what Paperless extracted. Its quality is Paperless's.
- A tool walking every way in reads each document's text several times. The second and later reads come from the cache,
  but pointing such tools at `All/` is cheaper. The README will say so.
- `document.md`'s times are in this computer's time zone, as in the other sources.

## 12. Decisions and open questions

Decided (10-Dec-2026):

1. Document folders are named `2026-03-14 Title (1234)`, with the id in the name.
2. The original file keeps its uploaded name (§4).
3. Nested tags are laid out as §3.1 proposes.
4. Real responses may be recorded from the library to get the shapes right. Recordings stay in a git-ignored folder
   (`tests/recordings/`). Only synthetic fixtures go into the repository.

Taken as recommended unless you say otherwise:

5. Unassigned documents appear only in `All/`.
6. `document.md` carries the content verbatim under `## Content`.
7. The "Read every document's sizes in the background" option is included, off by default.
8. Document versions (3.x): the current version only, plus a `**Versions:**` count.
9. (Item 4 above.)
10. A view-only Paperless user's token is recommended in the README; the code is the same either way.
11. Type id `paperless`, assembly `AnyFS.Sources.Paperless`, solution `anyfs-paperless.slnx`.
12. A walk every 10 minutes, 4 requests at a time.

## 13. Moving it into AnyFS as a built-in

Moved here from the README. The plugin is written against `AnyFS.Sdk` alone so it can become a built-in source later:

- Type id `paperless` and the setting names are what a built-in would use, so existing sources keep working after the
  move. A leftover plugin DLL is then refused as a duplicate, and the built-in wins.
- Namespace and assembly are already `AnyFS.Sources.Paperless`.
- `Bounded` stands in for `Parallel.ForEachAsync`, and `HttpClientHandler` for `SocketsHttpHandler`, because the trimmed
  host carries neither. The saved index is written with `Utf8JsonWriter` by hand: source-generated serialisation pulls
  in `System.Text.Encodings.Web`, which the host doesn't carry either. A built-in could use `AnyFS.Sources.Common`'s
  `RequestCache` for the texts.
- The move: copy the project to `src/Sources/Paperless/` in AnyFS, reference the SDK normally, and add it to
  `AnyFS.slnx`, `AnyFS.App.csproj` and `BuiltIns.cs`.
