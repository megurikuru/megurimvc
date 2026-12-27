using System.Security.Claims;
using System.Text.Json;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Meguri.Tests {
    public class ReactionControllerTests {
        [Fact]
        public async Task Toggle_AddsAndRemovesOnlyTheCurrentUsersSelectedReaction() {
            await using var db = CreateDatabase();
            db.Users.AddRange(User("viewer"), User("other"));
            db.Posts.Add(new Post {
                Id = 1,
                UserId = "other",
                FandomId = 1,
                Subject = "post",
                Body = "content"
            });
            db.Reactions.AddRange(
                new Reaction { UserId = "other", PostId = 1, Type = ReactionType.Like },
                new Reaction { UserId = "viewer", PostId = 1, Type = ReactionType.Bravo });
            await db.SaveChangesAsync();
            var controller = Controller(db, "viewer");

            var added = Assert.IsType<JsonResult>(await controller.Toggle("Post", 1, (int)ReactionType.Like));
            AssertToggleResult(added, hasReacted: true, count: 2);

            var removed = Assert.IsType<JsonResult>(await controller.Toggle("Post", 1, (int)ReactionType.Like));
            AssertToggleResult(removed, hasReacted: false, count: 1);
            Assert.Equal(2, await db.Reactions.CountAsync());
            Assert.Contains(await db.Reactions.ToListAsync(), reaction => reaction.UserId == "other" && reaction.Type == ReactionType.Like);
            Assert.Contains(await db.Reactions.ToListAsync(), reaction => reaction.UserId == "viewer" && reaction.Type == ReactionType.Bravo);
        }

        [Fact]
        public async Task Toggle_RejectsUndefinedReactionTypeWithoutSaving() {
            await using var db = CreateDatabase();
            var controller = Controller(db, "viewer");

            var result = Assert.IsType<BadRequestObjectResult>(await controller.Toggle("Post", 1, 999));

            Assert.Equal("Reaction_Error_InvalidReactionType", result.Value);
            Assert.Empty(await db.Reactions.ToListAsync());
        }

        [Fact]
        public async Task Toggle_RequiresAUserIdentifier() {
            await using var db = CreateDatabase();

            var result = await Controller(db).Toggle("Post", 1, (int)ReactionType.Like);

            Assert.IsType<UnauthorizedResult>(result);
            Assert.Empty(await db.Reactions.ToListAsync());
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task Toggle_ForbidsUnderageOrOptedOutViewerOnRestrictedPostAndComment(bool isSexual, bool isViolence) {
            await using var db = CreateDatabase();
            var adultOptOut = User("adultOptOut");
            adultOptOut.ShowSexual = false;
            adultOptOut.ShowViolence = false;
            var minor = new ApplicationUser {
                Id = "minor",
                UserName = "minor",
                DateOfBirth = DateOnly.FromDateTime(DateTime.UtcNow),
                ShowSexual = true,
                ShowViolence = true
            };
            db.Users.AddRange(User("owner"), adultOptOut, minor);
            db.Posts.Add(new Post {
                Id = 10,
                UserId = "owner",
                FandomId = 1,
                Subject = "restricted",
                Body = "body",
                IsPublic = true,
                IsSexual = isSexual,
                IsViolence = isViolence
            });
            db.Comments.Add(new Comment {
                Id = 20,
                DocId = 10,
                UserId = "owner",
                Number = 1,
                Text = "comment"
            });
            await db.SaveChangesAsync();

            Assert.IsType<ForbidResult>(await Controller(db, "adultOptOut").Toggle("Post", 10, (int)ReactionType.Like));
            Assert.IsType<ForbidResult>(await Controller(db, "minor").Toggle("Post", 10, (int)ReactionType.Like));
            Assert.IsType<ForbidResult>(await Controller(db, "minor").Toggle("Comment", 20, (int)ReactionType.Like));
            Assert.Empty(await db.Reactions.ToListAsync());
        }

        [Fact]
        public async Task Toggle_ReturnsNotFoundForDeletedCommentAndForbidsNonMemberMessage() {
            await using var db = CreateDatabase();
            db.Users.AddRange(User("viewer"), User("owner"));
            db.Posts.Add(new Post {
                Id = 1,
                UserId = "owner",
                FandomId = 1,
                Subject = "post",
                Body = "body",
                IsPublic = true
            });
            db.Comments.Add(new Comment {
                Id = 5,
                DocId = 1,
                UserId = "owner",
                Number = 1,
                Text = string.Empty,
                IsDeleted = true
            });
            var conv = new Conversation { Id = 50, Title = "Private" };
            conv.Members.Add(new ConversationMember { ConversationId = 50, UserId = "owner" });
            db.Conversations.Add(conv);
            db.Messages.AddRange(
                new Message { Id = 60, ConversationId = 50, SenderId = "owner", Body = "secret" },
                new Message { Id = 61, ConversationId = 50, SenderId = "owner", Body = string.Empty, IsDeleted = true });
            await db.SaveChangesAsync();

            Assert.IsType<NotFoundResult>(await Controller(db, "viewer").Toggle("Comment", 5, (int)ReactionType.Like));
            Assert.IsType<ForbidResult>(await Controller(db, "viewer").Toggle("Message", 60, (int)ReactionType.Like));
            Assert.IsType<NotFoundResult>(await Controller(db, "owner").Toggle("Message", 61, (int)ReactionType.Like));
            Assert.Empty(await db.Reactions.ToListAsync());
        }

        private static ApplicationDbContext CreateDatabase() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static ApplicationUser User(string id) => new() {
            Id = id,
            UserName = id,
            DateOfBirth = new DateOnly(2000, 1, 1)
        };

        private static ReactionController Controller(ApplicationDbContext db, string? userId = null) {
            var context = new DefaultHttpContext();
            if (userId != null) {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"));
            }
            var actionContext = new ActionContext(context, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new ReactionController(db, new TestLocalizer()) {
                ControllerContext = new ControllerContext(actionContext)
            };
        }

        private static void AssertToggleResult(JsonResult result, bool hasReacted, int count) {
            var value = JsonSerializer.SerializeToElement(result.Value);
            Assert.True(value.GetProperty("success").GetBoolean());
            Assert.Equal(hasReacted, value.GetProperty("hasReacted").GetBoolean());
            Assert.Equal(count, value.GetProperty("count").GetInt32());
        }

        private sealed class TestLocalizer : IStringLocalizer<SharedResource> {
            public LocalizedString this[string name] => new(name, name);
            public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }
    }
}
