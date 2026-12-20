using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Meguri.Data;
using Meguri.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Meguri.Controllers {
    public class SeoController : Controller {
        private static readonly XNamespace SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;

        public SeoController(ApplicationDbContext context, IConfiguration configuration) {
            _context = context;
            _configuration = configuration;
        }

        [HttpGet("/sitemap.xml")]
        public async Task<IActionResult> Sitemap() {
            var baseUri = GetBaseUri();
            var urls = new XElement(SitemapNamespace + "urlset",
                CreateUrlElement(baseUri));

            var publicPosts = await _context.Posts
                .AsNoTracking()
                .Where(post => post.IsPublic && !post.IsSexual && !post.IsViolence)
                .OrderBy(post => post.Id)
                .Select(post => new { post.Id, post.UpdatedAt })
                .ToListAsync();

            foreach (var post in publicPosts) {
                var location = new Uri(baseUri, $"Post/Details/{post.Id}");
                urls.Add(CreateUrlElement(location, post.UpdatedAt));
            }

            var publicProfiles = await _context.Users
                .AsNoTracking()
                .Where(user => user.IsProfilePublic && !user.IsWithdrawn && user.UserName != null)
                .Select(user => user.UserName!)
                .ToListAsync();

            foreach (var userName in publicProfiles.Where(UserNamePolicy.IsValid).OrderBy(name => name, StringComparer.Ordinal)) {
                var location = new Uri(baseUri, $"Profile/{Uri.EscapeDataString(userName)}");
                urls.Add(CreateUrlElement(location));
            }

            var document = new XDocument(urls);
            return Content(document.ToString(SaveOptions.DisableFormatting), "application/xml; charset=utf-8", Encoding.UTF8);
        }

        [HttpGet("/robots.txt")]
        public IActionResult Robots() {
            var sitemapUrl = new Uri(GetBaseUri(), "sitemap.xml");
            var content = string.Join("\n", new[] {
                "User-agent: *",
                "Allow: /",
                "Disallow: /Account/",
                "Disallow: /Manage/",
                "Disallow: /Message/",
                "Disallow: /Post/Create",
                "Disallow: /Post/Edit",
                "Disallow: /Post/Delete",
                "Disallow: /Post/PreviewMarkdown",
                $"Sitemap: {sitemapUrl}"
            });
            return Content(content, "text/plain; charset=utf-8", Encoding.UTF8);
        }

        private Uri GetBaseUri() {
            var configuredBaseUrl = _configuration["Site:BaseUrl"];
            if (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(baseUri.UserInfo)
                || !string.IsNullOrEmpty(baseUri.Query)
                || !string.IsNullOrEmpty(baseUri.Fragment)) {
                throw new InvalidOperationException("Configuration value 'Site:BaseUrl' must be an absolute HTTP or HTTPS URL without credentials, query, or fragment.");
            }

            return new Uri(baseUri.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
        }

        private static XElement CreateUrlElement(Uri location, DateTime? lastModified = null) {
            var element = new XElement(SitemapNamespace + "url",
                new XElement(SitemapNamespace + "loc", location.AbsoluteUri));
            if (lastModified.HasValue) {
                element.Add(new XElement(SitemapNamespace + "lastmod", lastModified.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
            }
            return element;
        }
    }
}