using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Meguri.Data;
using Meguri.Validation;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Services {
    public sealed record SitemapPostEntry(long Id, DateTime UpdatedAtUtc);

    public static class SitemapGenerator {
        public const string DefaultBaseUrl = "https://meguri.fans";
        public const int MaxUrls = 50_000;

        private static readonly XNamespace SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static async Task<int> GenerateAsync(
            ApplicationDbContext context,
            string outputPath,
            string? baseUrl = null,
            CancellationToken cancellationToken = default) {
            var baseUri = NormalizeBaseUri(string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl);

            var posts = await context.Posts
                .AsNoTracking()
                .Where(p => p.IsPublic && !p.IsSexual && !p.IsViolence)
                .OrderBy(p => p.Id)
                .Select(p => new SitemapPostEntry(p.Id, p.UpdatedAt))
                .ToListAsync(cancellationToken);

            var profiles = await context.Users
                .AsNoTracking()
                .Where(u => u.IsProfilePublic && !u.IsWithdrawn && u.UserName != null)
                .Select(u => u.UserName!)
                .ToListAsync(cancellationToken);

            var (document, urlCount) = BuildSitemapXml(baseUri, posts, profiles);
            await WriteAtomicallyAsync(outputPath, document, cancellationToken);
            return urlCount;
        }

        public static Uri NormalizeBaseUri(string baseUrl) {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || uri.AbsolutePath != "/"
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment)) {
                throw new ArgumentException(
                    "Site:BaseUrl must be an absolute HTTP or HTTPS URL without credentials, path, query, or fragment.",
                    nameof(baseUrl));
            }

            return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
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
                var updatedAtUtc = post.UpdatedAtUtc.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(post.UpdatedAtUtc, DateTimeKind.Utc)
                    : post.UpdatedAtUtc.ToUniversalTime();
                AddUrl(urlset, postUri, updatedAtUtc, ref urlCount);
            }

            foreach (var userName in profileUserNames
                         .Where(UserNamePolicy.IsValid)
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
                ?? throw new ArgumentException($"Invalid output path: {outputPath}", nameof(outputPath));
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
                    await writer.WriteAsync('\n');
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

        private static string ToUtf8XmlString(XDocument document) {
            using var writer = new Utf8StringWriter();
            document.Save(writer, SaveOptions.DisableFormatting);
            return writer.ToString();
        }

        private static void AddUrl(XElement urlset, Uri location, DateTime? lastModifiedUtc, ref int urlCount) {
            urlCount++;
            if (urlCount > MaxUrls) {
                throw new InvalidOperationException(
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

        private sealed class Utf8StringWriter : StringWriter {
            public override Encoding Encoding => Utf8NoBom;
        }
    }
}
