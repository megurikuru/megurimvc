using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.ViewModels.Fandom;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Meguri.Tests {
    public class FandomControllerTests {
        [Fact]
        public async Task JoinGet_DoesNotMutateMembershipAndBlocksExternalReturnUrl() {
            await using var db = CreateDatabase();
            db.Users.Add(new ApplicationUser { Id = "u1", UserName = "u1", DateOfBirth = new DateOnly(1995, 1, 1) });
            db.Fandoms.Add(new Fandom { Id = 2, Name = "Sub", ParentFandomId = 1 });
            await db.SaveChangesAsync();

            var result = Controller(db, "u1").JoinGet(2, "https://evil.example/csrf");

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Details", redirect.ActionName);
            Assert.Equal(2, redirect.RouteValues?["id"]);
            Assert.Empty(await db.FandomUsers.ToListAsync());
        }

        [Fact]
        public async Task Join_AddsTargetAndAncestorsAndBlocksExternalReturnUrl() {
            await using var db = CreateDatabase();
            db.Users.Add(new ApplicationUser { Id = "u1", UserName = "u1", DateOfBirth = new DateOnly(1995, 1, 1) });
            db.Fandoms.AddRange(
                new Fandom { Id = 2, Name = "Child", ParentFandomId = 1 },
                new Fandom { Id = 3, Name = "GrandChild", ParentFandomId = 2 });
            await db.SaveChangesAsync();

            var result = await Controller(db, "u1").Join(3, "https://evil.example");

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Details", redirect.ActionName);
            var joinedIds = await db.FandomUsers.Where(fu => fu.UserId == "u1").Select(fu => fu.FandomId).OrderBy(x => x).ToListAsync();
            Assert.Equal([1, 2, 3], joinedIds);
        }

        [Fact]
        public async Task Leave_RejectsRootFandomAndRemovesTargetPlusDescendants() {
            await using var db = CreateDatabase();
            db.Users.Add(new ApplicationUser { Id = "u1", UserName = "u1", DateOfBirth = new DateOnly(1995, 1, 1) });
            db.Fandoms.AddRange(
                new Fandom { Id = 2, Name = "Child", ParentFandomId = 1 },
                new Fandom { Id = 3, Name = "GrandChild", ParentFandomId = 2 });
            db.FandomUsers.AddRange(
                new FandomUser { FandomId = 1, UserId = "u1" },
                new FandomUser { FandomId = 2, UserId = "u1" },
                new FandomUser { FandomId = 3, UserId = "u1" });
            await db.SaveChangesAsync();

            Assert.IsType<BadRequestResult>(await Controller(db, "u1").Leave(1, null));

            var result = await Controller(db, "u1").Leave(2, "//evil.example");
            Assert.IsType<RedirectToActionResult>(result);
            var remainingIds = await db.FandomUsers.Where(fu => fu.UserId == "u1").Select(fu => fu.FandomId).ToListAsync();
            Assert.Equal([1], remainingIds);
        }

        [Fact]
        public async Task Details_FiltersRestrictedPostsForAnonymousAndMinorViewers() {
            await using var db = CreateDatabase();
            db.Users.AddRange(
                new ApplicationUser { Id = "owner", UserName = "owner", DateOfBirth = new DateOnly(1990, 1, 1) },
                new ApplicationUser {
                    Id = "minor",
                    UserName = "minor",
                    DateOfBirth = DateOnly.FromDateTime(DateTime.UtcNow),
                    ShowSexual = true,
                    ShowViolence = true
                });
            db.Posts.AddRange(
                new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "Safe", Body = "ok", IsPublic = true },
                new Post { Id = 2, UserId = "owner", FandomId = 1, Subject = "R18", Body = "nsfw", IsPublic = true, IsSexual = true },
                new Post { Id = 3, UserId = "owner", FandomId = 1, Subject = "LoginOnly", Body = "members", IsPublic = false });
            await db.SaveChangesAsync();

            var anonView = Assert.IsType<ViewResult>(await Controller(db).Details(1, null));
            var anonModel = Assert.IsType<FandomDetailsViewModel>(anonView.Model);
            Assert.Equal([1L], anonModel.FandomPosts.Select(p => p.Id));

            var minorView = Assert.IsType<ViewResult>(await Controller(db, "minor").Details(1, null));
            var minorModel = Assert.IsType<FandomDetailsViewModel>(minorView.Model);
            Assert.Equal([1L, 3L], minorModel.FandomPosts.Select(p => p.Id).OrderBy(x => x));
        }

        private static ApplicationDbContext CreateDatabase() {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Fandoms.Add(new Fandom { Id = 1, Name = "総合" });
            db.SaveChanges();
            return db;
        }

        private static FandomController Controller(ApplicationDbContext db, string? userId = null) {
            var httpContext = new DefaultHttpContext();
            if (userId != null) {
                httpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"));
            }
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new FandomController(db, new PassThroughLocalizer()) {
                ControllerContext = new ControllerContext(actionContext),
                Url = new LocalCheckUrlHelper(actionContext)
            };
        }

        private sealed class LocalCheckUrlHelper(ActionContext context) : IUrlHelper {
            public ActionContext ActionContext { get; } = context;
            public string? Action(UrlActionContext actionContext) => "/Fandom/Details/1";
            public string? Content(string? contentPath) => contentPath;
            public bool IsLocalUrl(string? url) =>
                !string.IsNullOrEmpty(url) && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal);
            public string? Link(string? routeName, object? values) => null;
            public string? RouteUrl(UrlRouteContext routeContext) => null;
        }

        private sealed class PassThroughLocalizer : IStringLocalizer<SharedResource> {
            public LocalizedString this[string name] => new(name, name);
            public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }
    }
}
