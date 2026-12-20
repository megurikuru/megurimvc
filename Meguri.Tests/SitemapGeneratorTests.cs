using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Tests {
    public class SitemapGeneratorTests {
        private static readonly XNamespace SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";

        [Theory]
        [InlineData("https://meguri.fans", "https://meguri.fans/")]
        [InlineData("https://meguri.fans/", "https://meguri.fans/")]
        [InlineData("http://localhost:5000", "http://localhost:5000/")]
        public void NormalizeBaseUri_AcceptsValidOrigins(string input, string expected) {
            Assert.Equal(expected, SitemapGenerator.NormalizeBaseUri(input).AbsoluteUri);
        }

        [Theory]
        [InlineData("ftp://meguri.fans")]
        [InlineData("https://user:pass@meguri.fans")]
        [InlineData("https://meguri.fans/sub")]
        [InlineData("https://meguri.fans?a=1")]
        [InlineData("https://meguri.fans#frag")]
        [InlineData("not-a-url")]
        public void NormalizeBaseUri_RejectsInvalidOrigins(string input) {
            Assert.Throws<ArgumentException>(() => SitemapGenerator.NormalizeBaseUri(input));
        }

        [Fact]
        public void BuildSitemapXml_BuildsExpectedOrderedUrlsAndLastMod() {
            var posts = new[] {
                new SitemapPostEntry(42, new DateTime(2026, 12, 1, 23, 30, 0, DateTimeKind.Utc)),
                new SitemapPostEntry(7, new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc))
            };
            var profiles = new[] { "zeta", "Alice", "details", "invalid-name", "Alice" };

            var (document, count) = SitemapGenerator.BuildSitemapXml(new Uri("https://example.test/"), posts, profiles);

            Assert.Equal(5, count);
            var urls = document.Root!.Elements(SitemapNamespace + "url").ToList();
            Assert.Equal(
                [
                    "https://example.test/",
                    "https://example.test/Post/Details/7",
                    "https://example.test/Post/Details/42",
                    "https://example.test/Profile/Alice",
                    "https://example.test/Profile/zeta"
                ],
                urls.Select(u => u.Element(SitemapNamespace + "loc")!.Value).ToArray());
            Assert.Null(urls[0].Element(SitemapNamespace + "lastmod"));
            Assert.Equal("2026-11-15", urls[1].Element(SitemapNamespace + "lastmod")!.Value);
            Assert.Equal("2026-12-01", urls[2].Element(SitemapNamespace + "lastmod")!.Value);
            Assert.Null(urls[3].Element(SitemapNamespace + "lastmod"));
        }

        [Fact]
        public void BuildSitemapXml_RejectsExceedingMaxUrls() {
            var posts = Enumerable.Range(1, SitemapGenerator.MaxUrls)
                .Select(id => new SitemapPostEntry(id, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

            Assert.Throws<InvalidOperationException>(() =>
                SitemapGenerator.BuildSitemapXml(new Uri("https://example.test/"), posts, []));
        }

        [Fact]
        public async Task GenerateAsync_WritesOnlyPublicUnrestrictedPostsAndValidPublicProfiles() {
            var tempDir = Path.Combine(Path.GetTempPath(), $"meguri-sitemap-test-{Guid.NewGuid():N}");
            try {
                await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
                db.Users.AddRange(
                    new ApplicationUser { Id = "u1", UserName = "PublicUser", IsProfilePublic = true },
                    new ApplicationUser { Id = "u2", UserName = "PrivateUser", IsProfilePublic = false },
                    new ApplicationUser { Id = "u3", UserName = "Withdrawn", IsProfilePublic = true, IsWithdrawn = true },
                    new ApplicationUser { Id = "u4", UserName = "details", IsProfilePublic = true },
                    new ApplicationUser { Id = "u5", UserName = "bad-name", IsProfilePublic = true });
                db.Posts.AddRange(
                    new Post { Id = 1, UserId = "u1", IsPublic = true },
                    new Post { Id = 2, UserId = "u1", IsPublic = false },
                    new Post { Id = 3, UserId = "u1", IsPublic = true, IsSexual = true },
                    new Post { Id = 4, UserId = "u1", IsPublic = true, IsViolence = true });
                await db.SaveChangesAsync();

                var outputPath = Path.Combine(tempDir, "wwwroot", "sitemap.xml");
                var count = await SitemapGenerator.GenerateAsync(db, outputPath, "https://example.test");

                Assert.Equal(3, count);
                var bytes = await File.ReadAllBytesAsync(outputPath);
                Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
                var parsed = XDocument.Parse(Encoding.UTF8.GetString(bytes));
                var urls = parsed.Root!.Elements(SitemapNamespace + "url").ToList();
                Assert.Equal(
                    [
                        "https://example.test/",
                        "https://example.test/Post/Details/1",
                        "https://example.test/Profile/PublicUser"
                    ],
                    urls.Select(u => u.Element(SitemapNamespace + "loc")!.Value).ToArray());

                var savedUpdatedAt = db.Posts.Single(p => p.Id == 1).UpdatedAt;
                Assert.Equal(
                    savedUpdatedAt.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    urls[1].Element(SitemapNamespace + "lastmod")!.Value);
                Assert.Single(Directory.GetFiles(Path.GetDirectoryName(outputPath)!));
            } finally {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task GenerateAsync_DefaultsBaseUrlWhenOmitted() {
            var tempDir = Path.Combine(Path.GetTempPath(), $"meguri-sitemap-test-{Guid.NewGuid():N}");
            try {
                await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
                var outputPath = Path.Combine(tempDir, "sitemap.xml");

                var count = await SitemapGenerator.GenerateAsync(db, outputPath, baseUrl: null);

                Assert.Equal(1, count);
                var parsed = XDocument.Load(outputPath);
                var loc = parsed.Root!.Element(SitemapNamespace + "url")!.Element(SitemapNamespace + "loc")!.Value;
                Assert.Equal("https://meguri.fans/", loc);
            } finally {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
