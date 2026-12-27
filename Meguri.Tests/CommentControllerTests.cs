using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Meguri.Tests {
    public class CommentControllerTests {
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task Create_ForbidsUnderageViewerOnRestrictedPost(bool isSexual, bool isViolence) {
            await using var db = CreateDatabase();
            db.Users.AddRange(
                AdultUser("owner"),
                new ApplicationUser {
                    Id = "minor",
                    UserName = "minor",
                    DateOfBirth = DateOnly.FromDateTime(DateTime.UtcNow),
                    ShowSexual = true,
                    ShowViolence = true
                });
            db.Posts.Add(new Post {
                Id = 1,
                UserId = "owner",
                FandomId = 1,
                Subject = "R-18",
                Body = "restricted",
                IsPublic = true,
                IsSexual = isSexual,
                IsViolence = isViolence
            });
            await db.SaveChangesAsync();

            var result = await Controller(db, "minor").Create(1, null, null, "hello", null, "/Post/Details/1");

            Assert.IsType<ForbidResult>(result);
            Assert.Empty(await db.Comments.ToListAsync());
        }

        [Fact]
        public async Task Create_RejectsParentCommentFromDifferentPost() {
            await using var db = CreateDatabase();
            db.Users.AddRange(AdultUser("owner"), AdultUser("viewer"));
            db.Posts.AddRange(
                new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "p1", Body = "b1", IsPublic = true },
                new Post { Id = 2, UserId = "owner", FandomId = 1, Subject = "p2", Body = "b2", IsPublic = true });
            db.Comments.Add(new Comment {
                Id = 100,
                DocId = 2,
                UserId = "owner",
                Number = 1,
                Text = "on post 2"
            });
            await db.SaveChangesAsync();

            var result = await Controller(db, "viewer").Create(1, null, 100, "cross-post reply", null, "/Post/Details/1");

            Assert.IsType<BadRequestResult>(result);
            Assert.Single(await db.Comments.ToListAsync());
        }

        [Fact]
        public async Task Create_RejectsReplyToDeletedParentComment() {
            await using var db = CreateDatabase();
            db.Users.AddRange(AdultUser("owner"), AdultUser("viewer"));
            db.Posts.Add(new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "p1", Body = "b1", IsPublic = true });
            db.Comments.Add(new Comment {
                Id = 100,
                DocId = 1,
                UserId = "owner",
                Number = 1,
                Text = string.Empty,
                IsDeleted = true
            });
            await db.SaveChangesAsync();

            var result = await Controller(db, "viewer").Create(1, null, 100, "reply to deleted", null, "/Post/Details/1");

            Assert.IsType<BadRequestResult>(result);
            Assert.Single(await db.Comments.ToListAsync());
        }

        [Theory]
        [InlineData("https://evil.example/phish")]
        [InlineData("//evil.example/phish")]
        public async Task Create_BlocksOpenRedirectOnExternalReturnUrl(string externalUrl) {
            await using var db = CreateDatabase();
            db.Users.AddRange(AdultUser("owner"), AdultUser("viewer"));
            db.Posts.Add(new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "p1", Body = "b1", IsPublic = true });
            await db.SaveChangesAsync();

            var result = await Controller(db, "viewer").Create(1, null, null, "safe comment", null, externalUrl);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Details", redirect.ActionName);
            Assert.Equal("Post", redirect.ControllerName);
            Assert.Equal(1L, redirect.RouteValues?["id"]);
            Assert.Single(await db.Comments.ToListAsync());
        }

        [Fact]
        public async Task Create_AllowsLocalReturnUrl() {
            await using var db = CreateDatabase();
            db.Users.AddRange(AdultUser("owner"), AdultUser("viewer"));
            db.Posts.Add(new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "p1", Body = "b1", IsPublic = true });
            await db.SaveChangesAsync();

            var result = await Controller(db, "viewer").Create(1, null, null, "hello", null, "/Post/Details/1#comments");

            var localRedirect = Assert.IsType<RedirectResult>(result);
            Assert.Equal("/Post/Details/1#comments", localRedirect.Url);
            Assert.Single(await db.Comments.ToListAsync());
        }

        private static ApplicationDbContext CreateDatabase() {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Fandoms.Add(new Fandom { Id = 1, Name = "創作" });
            db.SaveChanges();
            return db;
        }

        private static ApplicationUser AdultUser(string id) => new() {
            Id = id,
            UserName = id,
            DateOfBirth = new DateOnly(1995, 1, 1)
        };

        private static CommentController Controller(ApplicationDbContext db, string userId) {
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"))
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var controller = new CommentController(
                db,
                new StubR2StorageService(),
                new StubImageProcessingService(),
                new PassThroughLocalizer()) {
                ControllerContext = new ControllerContext(actionContext),
                Url = new LocalCheckUrlHelper(actionContext),
                TempData = new TempDataDictionary(httpContext, new StubTempDataProvider())
            };
            return controller;
        }

        private sealed class LocalCheckUrlHelper(ActionContext context) : IUrlHelper {
            public ActionContext ActionContext { get; } = context;
            public string? Action(UrlActionContext actionContext) => "/Post/Details/1";
            public string? Content(string? contentPath) => contentPath;
            public bool IsLocalUrl(string? url) =>
                !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal);
            public string? Link(string? routeName, object? values) => null;
            public string? RouteUrl(UrlRouteContext routeContext) => null;
        }

        private sealed class StubR2StorageService : IR2StorageService {
            public Task<string> UploadFileAsync(Stream stream, string key, string contentType = "image/webp", CancellationToken cancellationToken = default) => Task.FromResult(key);
            public Task<(Stream Stream, string ContentType)?> GetFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<(Stream, string)?>(null);
            public Task<(bool Found, long BytesWritten, bool ExceededLimit)> CopyFileToStreamAsync(string key, Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default) => Task.FromResult((false, 0L, false));
            public Task<string> GetPreSignedDownloadUrlAsync(string key, TimeSpan expiry, string? downloadFileName = null, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
            public Task<bool> DeleteFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(true);
            public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class StubImageProcessingService : IImageProcessingService {
            public Task<ProcessedImageResult> ProcessAndOptimizeImageAsync(IFormFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<ProcessedImageResult> ProcessAndOptimizeImageAsync(Stream inputStream, string fileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class PassThroughLocalizer : IStringLocalizer<SharedResource> {
            public LocalizedString this[string name] => new(name, name);
            public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }

        private sealed class StubTempDataProvider : ITempDataProvider {
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
        }
    }
}
