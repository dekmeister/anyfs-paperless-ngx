# AnyFS Paperless-ngx source (plugin)

A third-party [AnyFS](https://github.com/fiddyschmitt/AnyFS) source plugin that shows a
[Paperless-ngx](https://docs.paperless-ngx.com/) server's documents as files, read-only, through its REST API with an
API token. One source per server.

```
Paperless.md                                   the server, its version, the account, what is shown and left out
All/2026/2026-03-14 Invoice March (1234)/      every document, by the year it was created
    scan_0001.pdf                              the original, as uploaded
    archive.pdf                                the archived PDF/A, where Paperless made one
    content.txt                                Paperless's extracted / OCR text, verbatim
    document.md                                metadata, notes, then the text
By tag/Electronics/Datasheets/<document>/      a folder per tag; a child tag sits inside its parent
By correspondent/IEEE/<document>/
By document type/Datasheet/<document>/
Saved views/Recently added/<document>/         the documents each of the account's saved views shows
```

A document's folder has the same name and files, byte for byte, wherever it appears. The id at the end of its name keeps
it unique.

## Install

Download `AnyFS.Sources.Paperless.dll` from the latest [release](../../releases) (or the build artifact), copy it into the
`plugins` folder beside AnyFS's `settings` folder, and restart AnyFS. **Paperless-ngx** then appears under Add source.
Give it the server's address and an API token (Paperless: My Profile → API Auth Token).

The plugin only reads: its HTTP client refuses anything but GET and HEAD. Still, prefer a token from a user with view
permissions alone.

## Build and test

Needs the .NET 10 SDK and an AnyFS checkout beside this repository (`AnyFS.Sdk` is not on NuGet yet). Build against the
AnyFS version you run: the host refuses a plugin built against a newer SDK than its own.

```
<any folder>/
  AnyFS/              git clone https://github.com/fiddyschmitt/AnyFS   (e.g. git checkout v0.3.0)
  anyfs-paperless/    this repository
```

```bash
dotnet build anyfs-paperless.slnx -c Release     # -p:AnyFSRoot=/path/to/AnyFS/ if the checkout is elsewhere
dotnet test anyfs-paperless.slnx

# optional: against a real server (GET and HEAD only); the token is in a file holding the token alone
PAPERLESS_LIVE_URL=https://paperless.example.com PAPERLESS_LIVE_TOKEN_FILE=~/.config/anyfs-paperless/token \
  dotnet test tests/AnyFS.Sources.Paperless.Tests --filter PaperlessLiveTests
```

GitHub Actions builds and tests the plugin on every push, uploads the DLL as an artifact, and attaches it to a release
when a `v*` tag is pushed. A second workflow scans the history for secrets.

## Limits

- Read-only: no upload, edit or re-tag.
- Only a document's current version is shown. No thumbnails, previews, share links or history.
- Pointing a tool that reads every file at `All/` is cheaper than at the tag, correspondent or type folders, which repeat
  the same documents.
- `document.md`'s times are in this computer's time zone.

How it works (the index, keeping up with changes, API versions, errors, moving it into AnyFS as a built-in) is in
[docs/spec.md](docs/spec.md).
