using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Tests {
    public class PostControllerAccessTests {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task Details_AnonymousViewerCannotSeePrivateOrRestrictedPosts(bool isPublic, bool isSexual) {
            await using var db = CreateDatabase();
            db.Posts.Add(new Post {
                Id = 1,
                UserId = "owner",
                FandomId = 1,
                Subject = "private content",
                Body = "content",
                IsPublic = isPublic,
                IsSexual = isSexual
            });
            await db.SaveChangesAsync();

            var result = await Controller(db).Details(1);

            Assert.IsType<NotFoundResult>(result);
            Assert.Equal(0, await db.Posts.Where(post => post.Id == 1).Select(post => post.ViewCount).SingleAsync());
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task Details_UnderageViewerCannotSeeRestrictedPostsEvenWhenPublic(bool isSexual, bool isViolence) {
            await using var db = CreateDatabase();
            db.Users.Add(new ApplicationUser {
                Id = "viewer",
                UserName = "viewer",
                DateOfBirth = DateOnly.FromDateTime(DateTime.UtcNow)
            });
            db.Posts.Add(new Post {
                Id = 1,
                UserId = "owner",
                FandomId = 1,
                Subject = "restricted content",
                Body = "content",
                IsPublic = true,
                IsSexual = isSexual,
                IsViolence = isViolence
            });
            await db.SaveChangesAsync();

            var result = await Controller(db, "viewer").Details(1);

            Assert.IsType<NotFoundResult>(result);
            Assert.Equal(0, await db.Posts.Where(post => post.Id == 1).Select(post => post.ViewCount).SingleAsync());
        }

        private static ApplicationDbContext CreateDatabase() {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Fandoms.Add(new Fandom { Id = 1, Name = "Test" });
            db.SaveChanges();
            return db;
        }

        private static PostController Controller(ApplicationDbContext db, string? viewerId = null) {
            var context = new DefaultHttpContext();
            if (viewerId != null) {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, viewerId)], "test"));
            }
            var actionContext = new ActionContext(context, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new PostController(db, null!, null!, null!, new MarkdownService(), null!) {
                ControllerContext = new ControllerContext(actionContext)
            };
        }
    }
}
