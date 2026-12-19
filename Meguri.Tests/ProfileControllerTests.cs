using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.ViewModels.Profile;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Tests {
    public class ProfileControllerTests {
        [Fact]
        public async Task Details_LegacyUrlRedirectsToRegisteredCaseAndPreservesQuery() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Alice", isPublic: true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Details/alice", "?skip=10&x=y");

            var redirect = Assert.IsType<LocalRedirectResult>(await controller.Details("alice", 10));
            Assert.False(redirect.Permanent);
            Assert.Equal("/Profile/Alice?skip=10&x=y", redirect.Url);
        }

        [Fact]
        public async Task Details_CanonicalUrlDisplaysProfileWithoutRedirect() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Alice", isPublic: true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Alice");

            var view = Assert.IsType<ViewResult>(await controller.Details("Alice", null));
            var model = Assert.IsType<ProfileDetailsViewModel>(view.Model);
            Assert.Equal("Alice", model.Profile.UserName);
            Assert.False(model.IsOwner);
            Assert.Empty(model.Posts);
            Assert.Equal("Alice", model.Pagination.RouteValues["id"]);
        }

        [Theory]
        [InlineData("unknown", false, false)]
        [InlineData("Alice", false, false)]
        [InlineData("Alice", true, true)]
        public async Task Details_MissingPrivateOrWithdrawnUserReturnsNotFound(string name, bool isPublic, bool withdrawn) {
            await using var db = CreateDatabase();
            var user = User("owner", "Alice", isPublic);
            user.IsWithdrawn = withdrawn;
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/" + name);

            Assert.IsType<NotFoundResult>(await controller.Details(name, null));
        }

        [Fact]
        public async Task Details_PrivateProfileDoesNotRedirectAnonymousViewer() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Alice", isPublic: false));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Details/alice");

            Assert.IsType<NotFoundResult>(await controller.Details("alice", null));
        }

        [Fact]
        public async Task Details_OwnerSeesPrivateProfileAndAllPosts() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Alice", isPublic: false));
            db.Posts.AddRange(Post(1, false), Post(2, true, sexual: true), Post(3, true, violence: true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Alice", viewerId: "owner");

            var view = Assert.IsType<ViewResult>(await controller.Details("Alice", null));
            var model = Assert.IsType<ProfileDetailsViewModel>(view.Model);
            Assert.True(model.IsOwner);
            Assert.Equal(new long[] { 1, 2, 3 }, model.Posts.Select(post => post.Id).OrderBy(id => id));
        }

        [Fact]
        public async Task Details_AnonymousViewerOnlySeesPublicUnrestrictedPosts() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Alice", isPublic: true));
            db.Posts.AddRange(Post(1, false), Post(2, true, sexual: true), Post(3, true, violence: true), Post(4, true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Alice");

            var view = Assert.IsType<ViewResult>(await controller.Details("Alice", null));
            var model = Assert.IsType<ProfileDetailsViewModel>(view.Model);
            Assert.Equal(4, Assert.Single(model.Posts).Id);
            Assert.Equal(1, model.Pagination.TotalCount);
        }

        [Theory]
        [InlineData(true, false, new long[] { 2, 4 })]
        [InlineData(false, true, new long[] { 3, 4 })]
        [InlineData(false, false, new long[] { 4 })]
        public async Task Details_AuthenticatedAdultRespectsContentOptions(bool showSexual, bool showViolence, long[] expected) {
            await using var db = CreateDatabase();
            var viewer = User("viewer", "Bob", isPublic: false);
            viewer.ShowSexual = showSexual;
            viewer.ShowViolence = showViolence;
            db.Users.AddRange(User("owner", "Alice", isPublic: false), viewer);
            db.Posts.AddRange(Post(1, false), Post(2, true, sexual: true), Post(3, true, violence: true), Post(4, true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Alice", viewerId: "viewer");

            var view = Assert.IsType<ViewResult>(await controller.Details("Alice", null));
            var model = Assert.IsType<ProfileDetailsViewModel>(view.Model);
            Assert.False(model.IsOwner);
            Assert.Equal(expected, model.Posts.Select(post => post.Id).OrderBy(id => id));
        }

        [Fact]
        public async Task Details_MinorCannotSeeRestrictedPostsEvenWhenEnabled() {
            await using var db = CreateDatabase();
            var viewer = User("viewer", "Bob", isPublic: false);
            viewer.DateOfBirth = DateOnly.FromDateTime(DateTime.UtcNow);
            viewer.ShowSexual = true;
            viewer.ShowViolence = true;
            db.Users.AddRange(User("owner", "Alice", isPublic: true), viewer);
            db.Posts.AddRange(Post(2, true, sexual: true), Post(3, true, violence: true), Post(4, true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Alice", viewerId: "viewer");

            var view = Assert.IsType<ViewResult>(await controller.Details("Alice", null));
            Assert.Equal(4, Assert.Single(Assert.IsType<ProfileDetailsViewModel>(view.Model).Posts).Id);
        }

        [Fact]
        public async Task Details_PaginationClampsOutOfRangeSkipToLastPage() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Alice", isPublic: true));
            db.Posts.AddRange(Enumerable.Range(1, 12).Select(i => Post(i, true)));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Alice", "?skip=100");

            var view = Assert.IsType<ViewResult>(await controller.Details("Alice", 100));
            var model = Assert.IsType<ProfileDetailsViewModel>(view.Model);
            Assert.Equal(12, model.Pagination.TotalCount);
            Assert.Equal(10, model.Pagination.Skip);
            Assert.Equal(2, model.Posts.Count);
            Assert.True(model.Pagination.HasPrevious);
            Assert.False(model.Pagination.HasNext);
        }

        [Fact]
        public async Task Details_LegacyReservedUserRemainsAccessibleAtOldUrl() {
            await using var db = CreateDatabase();
            db.Users.Add(User("owner", "Details", isPublic: true));
            await db.SaveChangesAsync();
            var controller = Controller(db, "/Profile/Details/Details");

            var view = Assert.IsType<ViewResult>(await controller.Details("Details", null));
            Assert.Equal("Details", Assert.IsType<ProfileDetailsViewModel>(view.Model).Profile.UserName);
        }

        private static ApplicationDbContext CreateDatabase() {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Fandoms.Add(new Fandom { Id = 1, Name = "Test" });
            db.SaveChanges();
            return db;
        }

        private static ApplicationUser User(string id, string name, bool isPublic) => new() {
            Id = id, UserName = name, NormalizedUserName = name.ToUpperInvariant(), IsProfilePublic = isPublic,
            DateOfBirth = new DateOnly(2000, 1, 1)
        };

        private static Post Post(long id, bool isPublic, bool sexual = false, bool violence = false) => new() {
            Id = id, UserId = "owner", FandomId = 1, IsPublic = isPublic, IsSexual = sexual, IsViolence = violence
        };

        private static ProfileController Controller(ApplicationDbContext db, string path, string query = "", string? viewerId = null) {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Request.QueryString = new QueryString(query);
            if (viewerId != null) {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, viewerId)], "test"));
            }
            var actionContext = new ActionContext(context, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new ProfileController(db, new UpperInvariantLookupNormalizer()) {
                ControllerContext = new ControllerContext(actionContext), Url = new ProfileUrlHelper(actionContext)
            };
        }

        private sealed class ProfileUrlHelper(ActionContext context) : IUrlHelper {
            public ActionContext ActionContext { get; } = context;
            public string? Action(UrlActionContext actionContext) => throw new NotSupportedException();
            public string? Content(string? contentPath) => throw new NotSupportedException();
            public bool IsLocalUrl(string? url) => throw new NotSupportedException();
            public string? Link(string? routeName, object? values) => throw new NotSupportedException();
            public string? RouteUrl(UrlRouteContext routeContext) {
                if (routeContext.RouteName != "profile") return null;
                var values = new RouteValueDictionary(routeContext.Values);
                return "/Profile/" + values["id"];
            }
        }
    }
}
