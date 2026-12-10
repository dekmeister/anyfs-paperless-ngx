using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using AnyFS.Sdk;

namespace AnyFS.Sources.Paperless;

/// <summary>
/// Paperless-ngx (type <c>paperless</c>, folder <c>paperless</c>): one Paperless-ngx server's documents, read-only, through
/// its REST API with an API token. Written as a third-party plugin against <c>AnyFS.Sdk</c> alone, so that it can move
/// into AnyFS as a built-in source with its type id and settings unchanged.
/// </summary>
public sealed class PaperlessPlugin : ISourcePlugin, IValidatable, ITestable
{
    public string TypeId => "paperless";

    public string DisplayName => "Paperless-ngx";

    public string Description => "A Paperless-ngx server's documents, each a folder of its original file, its archived PDF, its text and a Markdown of its metadata and notes; by year, tag, correspondent, document type and saved view. Read-only, through the REST API with an API token.";

    public string TypeFolder => "paperless";

    public Stream? OpenIcon() => null;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(PaperlessSettings);

    public object CreateDefaultSettings() => new PaperlessSettings();

    public ISource CreateSource(object settings) => new PaperlessSource((PaperlessSettings)settings);

    /// <summary>The server's host, and its folder where it is in one: <c>paperless.example.com</c>, <c>example.com paperless</c>.</summary>
    public string? SuggestName(object settings)
    {
        if (((PaperlessSettings)settings).Url is not { } url)
        {
            return null;
        }

        var folder = url.AbsolutePath.Trim('/').Replace('/', ' ');
        var safe = SafeNames.Suggested(folder.Length == 0 ? url.Host : $"{url.Host} {folder}");
        return safe.Length == 0 ? null : safe;
    }

    /// <summary>The address is stored tidied (<see cref="PaperlessSettings.Tidy"/>).</summary>
    public void NormaliseSettings(object settings)
    {
        var s = (PaperlessSettings)settings;
        s.Address = s.Url?.AbsoluteUri ?? (s.Address ?? "").Trim();
    }

    public IEnumerable<ValidationMessage> Validate(object settings)
    {
        var s = (PaperlessSettings)settings;
        if (s.Url is null)
        {
            yield return new ValidationMessage("The address is an http or https address, like https://paperless.example.com.", nameof(PaperlessSettings.Address));
        }

        if (s.Token is null)
        {
            yield return new ValidationMessage("The API token is needed: Paperless shows it on the My Profile page.", nameof(PaperlessSettings.ApiToken));
        }

        if (s.RefreshSeconds is < 0 or > 86_400)
        {
            yield return new ValidationMessage("Use Paperless's answers for must be between 0 and 86400 seconds (a day).", nameof(PaperlessSettings.RefreshSeconds));
        }

        if (s.WalkMinutes is < 0 or > 7 * 24 * 60)
        {
            yield return new ValidationMessage("The walk interval must be between 0 and 10080 minutes (a week).", nameof(PaperlessSettings.WalkMinutes));
        }

        if (s.Concurrency is < 1 or > 16)
        {
            yield return new ValidationMessage("Requests at a time must be between 1 and 16.", nameof(PaperlessSettings.Concurrency));
        }
    }

    public Task<TestResult> TestAsync(object settings, IProgress<string> progress, CancellationToken ct)
        => TestAsync((PaperlessSettings)settings, progress, handler: null, ct);

    /// <summary>Signs in the way the source will, and says who to, as whom, and how many documents the account sees.</summary>
    internal static async Task<TestResult> TestAsync(PaperlessSettings s, IProgress<string> progress, HttpMessageHandler? handler, CancellationToken ct)
    {
        if (s.Url is not { } url)
        {
            return new TestResult(false, "The address is not an http or https address.");
        }

        if (s.Token is not { } token)
        {
            return new TestResult(false, "No API token is set.");
        }

        try
        {
            using var api = new PlApi(url, token, handler ?? PlApi.CreateHandler(s.TrustAnyCertificate, watcher: null), s.RequestsAtOnce);
            progress.Report($"Signing in to {url.Host}");
            var count = await api.CountAsync("documents/", "fields=id", ct).ConfigureAwait(false);
            string? user = null;
            try
            {
                using var profile = await api.GetJsonAsync("profile/", ct).ConfigureAwait(false);
                user = PlJson.Str(profile.RootElement, "username");
            }
            catch (VfsException)
            {
                // a token whose user may not read its profile still reads documents
            }

            var release = api.ServerVersion is { } v ? $"Paperless-ngx {v}, " : "";
            var who = user is null ? "" : $" as {user}";
            var documents = count == 1 ? "1 document" : $"{count.ToString("N0", CultureInfo.InvariantCulture)} documents";
            return new TestResult(true, $"Signed in to {url.Host} ({release}API {api.Version}){who}: {documents} visible to this account.");
        }
        catch (VfsException ex)
        {
            return new TestResult(false, ex.Message);
        }
    }
}
