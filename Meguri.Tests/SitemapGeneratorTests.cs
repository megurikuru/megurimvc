using System.Text;
using System.Xml.Linq;
using Meguri.SitemapGenerator;
using Meguri.Validation;

namespace Meguri.Tests {
    public class SitemapGeneratorTests {
        [Fact]
        public void ReadConnectionStringFromJson_HandlesCommentsTrailingCommasAndBom() {
            var json = """
                {
                  // line comment
                  /* block comment */
                  "ConnectionStrings": {
                    "DefaultConnection": "Server=db.example.test;Port=5432;Database=meguri;Username=app;Password=secret;",
                  },
                }
                """;
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray();

            var connectionString = SitemapCli.ReadConnectionStringFromJson(bytes);

            Assert.Equal("Server=db.example.test;Port=5432;Database=meguri;Username=app;Password=secret;", connectionString);
        }

        [Fact]
        public void ReadConnectionStringFromJson_ThrowsWhenMissing() {
            var bytes = Encoding.UTF8.GetBytes("""{ "ConnectionStrings": {} }""");

            Assert.Throws<SitemapCliException>(() => SitemapCli.ReadConnectionStringFromJson(bytes));
        }

        [Theory]
        [InlineData("https://meguri.fans", "https://meguri.fans/")]
        [InlineData("https://meguri.fans/", "https://meguri.fans/")]
        [InlineData("http://localhost:5000", "http://localhost:5000/")]
        public void NormalizeBaseUri_AcceptsValidOrigins(string input, string expected) {
            Assert.Equal(expected, SitemapCli.NormalizeBaseUri(input).AbsoluteUri);
        }

        [Theory]
        [InlineData("ftp://meguri.fans")]
        [InlineData("https://user:pass@meguri.fans")]
        [InlineData("https://meguri.fans/sub")]
        [InlineData("https://meguri.fans?a=1")]
        [InlineData("https://meguri.fans#frag")]
        [InlineData("not-a-url")]
        public void NormalizeBaseUri_RejectsInvalidOrigins(string input) {
            Assert.Throws<SitemapCliException>(() => SitemapCli.NormalizeBaseUri(input));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("a")]
        [InlineData("Alice_012")]
        [InlineData("123456789012345")]
        [InlineData("1234567890123456")]
        [InlineData("details")]
        [InlineData("DETAILS")]
        [InlineData("index")]
        [InlineData("edit")]
        [InlineData("settings")]
        [InlineData("search")]
        [InlineData("follow")]
        [InlineData("a-b")]
        [InlineData("a.b")]
        [InlineData("あ")]
        public void IsValidProfileUserName_MatchesUserNamePolicy(string? name) {
            Assert.Equal(UserNamePolicy.IsValid(name), SitemapCli.IsValidProfileUserName(name));
        }

        [Fact]
        public void BuildSitemapXml_BuildsExpectedOrderedUrlsAndLastMod() {
            var posts = new[] {
                new SitemapPostEntry(42, new DateTime(2026, 12, 1, 23, 30, 0, DateTimeKind.Utc)),
                new SitemapPostEntry(7, new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc))
            };
            var profiles = new[] { "zeta", "Alice", "details", "invalid-name", "Alice" };

            var (document, count) = SitemapCli.BuildSitemapXml(new Uri("https://example.test/"), posts, profiles);

            Assert.Equal(5, count);
            XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
            var urls = document.Root!.Elements(ns + "url").ToList();
            Assert.Equal(
                [
                    "https://example.test/",
                    "https://example.test/Post/Details/7",
                    "https://example.test/Post/Details/42",
                    "https://example.test/Profile/Alice",
                    "https://example.test/Profile/zeta"
                ],
                urls.Select(u => u.Element(ns + "loc")!.Value).ToArray());
            Assert.Null(urls[0].Element(ns + "lastmod"));
            Assert.Equal("2026-11-15", urls[1].Element(ns + "lastmod")!.Value);
            Assert.Equal("2026-12-01", urls[2].Element(ns + "lastmod")!.Value);
            Assert.Null(urls[3].Element(ns + "lastmod"));
        }

        [Fact]
        public void BuildSitemapXml_RejectsExceedingMaxUrls() {
            var posts = Enumerable.Range(1, SitemapCli.MaxUrls)
                .Select(id => new SitemapPostEntry(id, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

            Assert.Throws<SitemapCliException>(() =>
                SitemapCli.BuildSitemapXml(new Uri("https://example.test/"), posts, []));
        }

        [Fact]
        public void ParseArguments_SupportsFlagsAndEnvironmentFallbacks() {
            var env = new Dictionary<string, string?> {
                ["APPSETTINGS_FILE"] = "/etc/meguri/appsettings.json",
                ["SITEMAP_OUTPUT"] = "/var/www/meguri/wwwroot/sitemap.xml",
                ["SITE_BASE_URL"] = "https://env.example.test"
            };

            var fromEnv = SitemapCli.ParseArguments([], key => env.GetValueOrDefault(key));
            Assert.EndsWith(Path.Combine("meguri", "appsettings.json"), fromEnv.AppSettingsPath);
            Assert.EndsWith(Path.Combine("wwwroot", "sitemap.xml"), fromEnv.OutputPath);
            Assert.Equal("https://env.example.test/", fromEnv.BaseUri.AbsoluteUri);

            var fromArgs = SitemapCli.ParseArguments(
                ["--appsettings=/tmp/a.json", "-o", "/tmp/out.xml", "--base-url", "https://cli.example.test"],
                key => env.GetValueOrDefault(key));
            Assert.EndsWith("a.json", fromArgs.AppSettingsPath);
            Assert.EndsWith("out.xml", fromArgs.OutputPath);
            Assert.Equal("https://cli.example.test/", fromArgs.BaseUri.AbsoluteUri);
        }

        [Fact]
        public async Task WriteAtomicallyAsync_WritesUtf8WithoutBomAndReplacesExistingFile() {
            var tempDir = Path.Combine(Path.GetTempPath(), $"meguri-sitemap-test-{Guid.NewGuid():N}");
            try {
                var outputPath = Path.Combine(tempDir, "nested", "sitemap.xml");
                var (doc1, _) = SitemapCli.BuildSitemapXml(new Uri("https://example.test/"), [], []);
                var (doc2, _) = SitemapCli.BuildSitemapXml(
                    new Uri("https://example.test/"),
                    [new SitemapPostEntry(1, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc))],
                    []);

                await SitemapCli.WriteAtomicallyAsync(outputPath, doc1);
                await SitemapCli.WriteAtomicallyAsync(outputPath, doc2);

                var bytes = await File.ReadAllBytesAsync(outputPath);
                Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
                var parsed = XDocument.Parse(Encoding.UTF8.GetString(bytes));
                XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
                Assert.Contains(
                    parsed.Root!.Elements(ns + "url").Select(u => u.Element(ns + "loc")!.Value),
                    loc => loc == "https://example.test/Post/Details/1");
                Assert.Single(Directory.GetFiles(Path.GetDirectoryName(outputPath)!));
            } finally {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task RunAsync_HelpExitsZeroAndPrintsUsage() {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var exitCode = await SitemapCli.RunAsync(["--help"], stdout, stderr);

            Assert.Equal(0, exitCode);
            Assert.Contains("Usage: meguri-sitemap", stdout.ToString());
            Assert.Empty(stderr.ToString());
        }
    }
}
