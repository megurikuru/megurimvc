using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Npgsql;

namespace Meguri.SitemapGenerator;

public sealed record SitemapPostEntry(long Id, DateTime UpdatedAtUtc);

public sealed record SitemapOptions(
    string AppSettingsPath,
    string OutputPath,
    Uri BaseUri,
    bool ShowHelp = false);

public sealed class SitemapCliException : Exception {
    public SitemapCliException(string message) : base(message) {
    }
}

public static class SitemapCli {
    public const string DefaultBaseUrl = "https://meguri.fans";
    public const int MaxUrls = 50_000;

    private static readonly XNamespace SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // Must match Meguri.Validation.UserNamePolicy.ReservedNames
    private static readonly HashSet<string> ReservedUserNames = new(StringComparer.OrdinalIgnoreCase) {
        "details", "index", "edit", "settings", "search", "follow"
    };

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default) {
        try {
            var options = ParseArguments(args, getEnvironmentVariable);
            if (options.ShowHelp) {
                WriteUsage(stdout);
                return 0;
            }

            if (!File.Exists(options.AppSettingsPath)) {
                throw new SitemapCliException($"appsettings file not found: {options.AppSettingsPath}");
            }

            var connectionString = ReadConnectionString(options.AppSettingsPath);
            var (posts, profiles) = await FetchEntriesAsync(connectionString, cancellationToken);
            var (document, urlCount) = BuildSitemapXml(options.BaseUri, posts, profiles);
            await WriteAtomicallyAsync(options.OutputPath, document, cancellationToken);

            await stdout.WriteLineAsync($"Generated {options.OutputPath}: {urlCount} URLs");
            return 0;
        } catch (SitemapCliException ex) {
            await stderr.WriteLineAsync(ex.Message);
            return 1;
        } catch (NpgsqlException ex) {
            await stderr.WriteLineAsync($"Database error: {ex.Message}");
            return 1;
        } catch (Exception ex) {
            await stderr.WriteLineAsync($"Error: {ex.Message}");
            return 1;
        }
    }

    public static SitemapOptions ParseArguments(
        string[] args,
        Func<string, string?>? getEnvironmentVariable = null,
        string? currentDirectory = null,
        string? baseDirectory = null) {
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var cwd = currentDirectory ?? Directory.GetCurrentDirectory();
        var appDir = baseDirectory ?? AppContext.BaseDirectory;

        string? appsettingsPath = null;
        string? outputPath = null;
        string? baseUrl = null;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++) {
            var arg = args[i];
            if (arg is "-h" or "--help") {
                showHelp = true;
                continue;
            }

            if (TryMatchOption(args, ref i, "--appsettings", "-a", out var appsettingsValue)) {
                appsettingsPath = appsettingsValue;
            } else if (TryMatchOption(args, ref i, "--output", "-o", out var outputValue)) {
                outputPath = outputValue;
            } else if (TryMatchOption(args, ref i, "--base-url", "-u", out var baseUrlValue)) {
                baseUrl = baseUrlValue;
            } else {
                throw new SitemapCliException($"Unknown option: {arg}. Use --help for usage.");
            }
        }

        if (showHelp) {
            return new SitemapOptions(string.Empty, string.Empty, new Uri(DefaultBaseUrl + "/"), ShowHelp: true);
        }

        appsettingsPath ??= NonEmptyOrNull(getEnv("APPSETTINGS_FILE"));
        if (appsettingsPath is null) {
            var cwdCandidate = Path.Combine(cwd, "appsettings.json");
            var appDirCandidate = Path.Combine(appDir, "appsettings.json");
            appsettingsPath = File.Exists(cwdCandidate) ? cwdCandidate : appDirCandidate;
        }

        var fullAppSettingsPath = Path.GetFullPath(appsettingsPath, cwd);

        outputPath ??= NonEmptyOrNull(getEnv("SITEMAP_OUTPUT"));
        if (outputPath is null) {
            var settingsDirectory = Path.GetDirectoryName(fullAppSettingsPath) ?? cwd;
            outputPath = Path.Combine(settingsDirectory, "wwwroot", "sitemap.xml");
        }

        var fullOutputPath = Path.GetFullPath(outputPath, cwd);

        baseUrl ??= NonEmptyOrNull(getEnv("SITE_BASE_URL")) ?? DefaultBaseUrl;
        var baseUri = NormalizeBaseUri(baseUrl);

        return new SitemapOptions(fullAppSettingsPath, fullOutputPath, baseUri);
    }

    public static Uri NormalizeBaseUri(string baseUrl) {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)) {
            throw new SitemapCliException(
                "Base URL must be an absolute HTTP or HTTPS URL without credentials, path, query, or fragment.");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    public static string ReadConnectionString(string appsettingsPath) {
        var bytes = File.ReadAllBytes(appsettingsPath);
        return ReadConnectionStringFromJson(bytes, appsettingsPath);
    }

    public static string ReadConnectionStringFromJson(ReadOnlySpan<byte> utf8Json, string sourceLabel = "appsettings.json") {
        // Strip UTF-8 BOM because JsonDocument.Parse does not skip it automatically.
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF) {
            utf8Json = utf8Json[3..];
        }

        var options = new JsonDocumentOptions {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        try {
            using var document = JsonDocument.Parse(utf8Json.ToArray(), options);
            if (document.RootElement.ValueKind != JsonValueKind.Object) {
                throw new SitemapCliException($"Invalid JSON root in {sourceLabel}.");
            }

            if (TryGetPropertyIgnoreCase(document.RootElement, "ConnectionStrings", out var connectionStrings)
                && connectionStrings.ValueKind == JsonValueKind.Object
                && TryGetPropertyIgnoreCase(connectionStrings, "DefaultConnection", out var defaultConnection)
                && defaultConnection.ValueKind == JsonValueKind.String) {
                var value = defaultConnection.GetString();
                if (!string.IsNullOrWhiteSpace(value)) {
                    return value;
                }
            }

            throw new SitemapCliException($"ConnectionStrings:DefaultConnection is missing or empty in {sourceLabel}.");
        } catch (JsonException ex) {
            throw new SitemapCliException($"Failed to parse {sourceLabel}: {ex.Message}");
        }
    }

    public static bool IsValidProfileUserName(string? name) {
        if (string.IsNullOrEmpty(name) || name.Length > 15 || ReservedUserNames.Contains(name)) {
            return false;
        }

        foreach (var c in name) {
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')) {
                return false;
            }
        }

        return true;
    }

    public static (XDocument Document, int UrlCount) BuildSitemapXml(
        Uri baseUri,
        IEnumerable<SitemapPostEntry> posts,
        IEnumerable<string> profileUserNames) {
        var normalizedBaseUri = NormalizeBaseUri(baseUri.AbsoluteUri);
        var urlset = new XElement(SitemapNamespace + "urlset");

        var urlCount = 0;
        AddUrl(urlset, normalizedBaseUri, null, ref urlCount);

        foreach (var post in posts.OrderBy(p => p.Id)) {
            var postUri = new Uri(normalizedBaseUri, $"Post/Details/{post.Id}");
            AddUrl(urlset, postUri, post.UpdatedAtUtc.ToUniversalTime(), ref urlCount);
        }

        foreach (var userName in profileUserNames
                     .Where(IsValidProfileUserName)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(name => name, StringComparer.Ordinal)) {
            var profileUri = new Uri(normalizedBaseUri, $"Profile/{Uri.EscapeDataString(userName)}");
            AddUrl(urlset, profileUri, null, ref urlCount);
        }

        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null), urlset);
        return (document, urlCount);
    }

    public static async Task WriteAtomicallyAsync(
        string outputPath,
        XDocument document,
        CancellationToken cancellationToken = default) {
        var fullOutputPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutputPath)
            ?? throw new SitemapCliException($"Invalid output path: {outputPath}");
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".sitemap-{Guid.NewGuid():N}.tmp");
        try {
            var xmlContent = ToUtf8XmlString(document);
            var streamOptions = new FileStreamOptions {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) {
                streamOptions.UnixCreateMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            }

            await using (var stream = new FileStream(tempPath, streamOptions))
            await using (var writer = new StreamWriter(stream, Utf8NoBom)) {
                await writer.WriteAsync(xmlContent.AsMemory(), cancellationToken);
                await writer.WriteLineAsync();
                await writer.FlushAsync(cancellationToken);
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
        } catch {
            try {
                if (File.Exists(tempPath)) {
                    File.Delete(tempPath);
                }
            } catch {
                // Best-effort cleanup of temp file.
            }

            throw;
        }
    }

    public static string ToUtf8XmlString(XDocument document) {
        using var writer = new Utf8StringWriter();
        document.Save(writer, SaveOptions.DisableFormatting);
        return writer.ToString();
    }

    private static async Task<(List<SitemapPostEntry> Posts, List<string> Profiles)> FetchEntriesAsync(
        string connectionString,
        CancellationToken cancellationToken) {
        var posts = new List<SitemapPostEntry>();
        var profiles = new List<string>();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        const string postsSql = """
            SELECT "Id", "UpdatedAt"
            FROM public."Posts"
            WHERE "IsPublic" = TRUE
              AND "IsSexual" = FALSE
              AND "IsViolence" = FALSE
            ORDER BY "Id"
            """;

        await using (var postsCommand = new NpgsqlCommand(postsSql, connection))
        await using (var reader = await postsCommand.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
                var id = reader.GetInt64(0);
                var updatedAt = reader.GetDateTime(1);
                var updatedAtUtc = updatedAt.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(updatedAt, DateTimeKind.Utc)
                    : updatedAt.ToUniversalTime();
                posts.Add(new SitemapPostEntry(id, updatedAtUtc));
            }
        }

        const string profilesSql = """
            SELECT "UserName"
            FROM public."AspNetUsers"
            WHERE "IsProfilePublic" = TRUE
              AND "IsWithdrawn" = FALSE
              AND "UserName" IS NOT NULL
            """;

        await using (var profilesCommand = new NpgsqlCommand(profilesSql, connection))
        await using (var reader = await profilesCommand.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
                var userName = reader.GetString(0);
                if (IsValidProfileUserName(userName)) {
                    profiles.Add(userName);
                }
            }
        }

        return (posts, profiles);
    }

    private static void AddUrl(XElement urlset, Uri location, DateTime? lastModifiedUtc, ref int urlCount) {
        urlCount++;
        if (urlCount > MaxUrls) {
            throw new SitemapCliException(
                $"Sitemap exceeds the {MaxUrls:N0} URL limit; generate a sitemap index and multiple files.");
        }

        var urlElement = new XElement(
            SitemapNamespace + "url",
            new XElement(SitemapNamespace + "loc", location.AbsoluteUri));

        if (lastModifiedUtc.HasValue) {
            urlElement.Add(new XElement(
                SitemapNamespace + "lastmod",
                lastModifiedUtc.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        urlset.Add(urlElement);
    }

    private static bool TryMatchOption(string[] args, ref int index, string longName, string shortName, out string value) {
        var current = args[index];
        if (current == longName || current == shortName) {
            if (index + 1 >= args.Length) {
                throw new SitemapCliException($"Option {current} requires a value.");
            }

            value = args[++index];
            return true;
        }

        var prefix = longName + "=";
        if (current.StartsWith(prefix, StringComparison.Ordinal)) {
            value = current[prefix.Length..];
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value) {
        foreach (var property in obj.EnumerateObject()) {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? NonEmptyOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static void WriteUsage(TextWriter output) {
        output.WriteLine("""
            Usage: meguri-sitemap [options]

            Generates a static sitemap.xml from PostgreSQL using ConnectionStrings:DefaultConnection.

            Options:
              -a, --appsettings <path>  Path to appsettings.json (env: APPSETTINGS_FILE)
                                        Default: ./appsettings.json, or next to executable
              -o, --output <path>       Output sitemap.xml path (env: SITEMAP_OUTPUT)
                                        Default: <appsettings directory>/wwwroot/sitemap.xml
              -u, --base-url <url>      Public site base URL (env: SITE_BASE_URL)
                                        Default: https://meguri.fans
              -h, --help                Show this help message
            """);
    }

    private sealed class Utf8StringWriter : StringWriter {
        public override Encoding Encoding => Utf8NoBom;
    }
}
