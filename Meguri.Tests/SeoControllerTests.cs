using System.Xml.Linq;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Meguri.Tests {
    public class SeoControllerTests {
        [Fact]
        public async Task Sitemap_ContainsOnlyPublicIndexablePostsAndProfiles() {
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Users.AddRange(
                new ApplicationUser { Id = "public", UserName = "PublicUser", IsProfilePublic = true },
                new ApplicationUser { Id = "private", UserName = "PrivateUser", IsProfilePublic = false },
                new ApplicationUser { Id = "withdrawn", UserName = "WithdrawnUser", IsProfilePublic = true, IsWithdrawn = true });
            db.Posts.AddRange(
                new Post { Id = 1, UserId = "public", IsPublic = true, UpdatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) },
                new Post { Id = 2, UserId = "public", IsPublic = false },
                new Post { Id = 3, UserId = "public", IsPublic = true, IsSexual = true },
                new Post { Id = 4, UserId = "public", IsPublic = true, IsViolence = true });
            await db.SaveChangesAsync();
            var controller = new SeoController(db, CreateConfiguration());

            var result = Assert.IsType<ContentResult>(await controller.Sitemap());
            Assert.Equal("application/xml; charset=utf-8", result.ContentType);
            var document = XDocument.Parse(result.Content!);
            XNamespace sitemap = "http://www.sitemaps.org/schemas/sitemap/0.9";
            var locations = document.Root!.Elements(sitemap + "url")
                .Select(url => url.Element(sitemap + "loc")!.Value)
                .ToArray();

            Assert.Equal(new[] {
                "https://example.test/",
                "https://example.test/Post/Details/1",
                "https://example.test/Profile/PublicUser"
            }, locations);
            var savedUpdatedAt = db.Posts.Single(post => post.Id == 1).UpdatedAt;
            Assert.Equal(savedUpdatedAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                document.Root.Elements(sitemap + "url").ElementAt(1).Element(sitemap + "lastmod")!.Value);
        }

        [Fact]
        public void Robots_ReferencesCanonicalSitemapAndDisallowsPrivateAreas() {
            var controller = new SeoController(null!, CreateConfiguration());

            var result = Assert.IsType<ContentResult>(controller.Robots());

            Assert.Equal("text/plain; charset=utf-8", result.ContentType);
            Assert.Contains("Disallow: /Manage/", result.Content);
            Assert.Contains("Disallow: /Message/", result.Content);
            Assert.Contains("Sitemap: https://example.test/sitemap.xml", result.Content);
        }

        private static IConfiguration CreateConfiguration() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["Site:BaseUrl"] = "https://example.test/"
            })
            .Build();
    }
}