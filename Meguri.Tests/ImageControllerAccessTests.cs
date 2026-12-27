using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meguri.Tests {
    public class ImageControllerAccessTests {
        [Fact]
        public async Task File_DeniesUnattachedOtherUserImageAndAllowsOwner() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2();
            db.Users.AddRange(AdultUser("owner"), AdultUser("viewer"));
            db.Images.Add(CreateImage(1, "owner", "owner/1.webp", r2));
            await db.SaveChangesAsync();

            Assert.IsType<UnauthorizedResult>(await Controller(db, r2).File(1));
            Assert.IsType<ForbidResult>(await Controller(db, r2, "viewer").File(1));
            Assert.IsType<FileStreamResult>(await Controller(db, r2, "owner").File(1));
        }

        [Fact]
        public async Task File_DeniesNonMemberDmImageAndAllowsConversationMember() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2();
            db.Users.AddRange(AdultUser("alice"), AdultUser("bob"), AdultUser("eve"));
            db.Images.Add(CreateImage(2, "alice", "alice/2.webp", r2));

            var conv = new Conversation { Id = 10, Title = "DM" };
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = "alice" });
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = "bob" });
            var msg = new Message { Id = 20, ConversationId = 10, SenderId = "alice", Body = "hi" };
            msg.MessageImages.Add(new MessageImage { MessageId = 20, ImageId = 2, DisplayOrder = 0 });
            conv.Messages.Add(msg);
            db.Conversations.Add(conv);
            await db.SaveChangesAsync();

            Assert.IsType<ForbidResult>(await Controller(db, r2, "eve").File(2));
            Assert.IsType<FileStreamResult>(await Controller(db, r2, "bob").File(2));
        }

        [Fact]
        public async Task File_EnforcesR18PostZoningAndAllowsPublicUnrestrictedPostImage() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2();
            var optedOut = AdultUser("optedOut");
            optedOut.ShowSexual = false;
            var optedIn = AdultUser("optedIn");
            optedIn.ShowSexual = true;
            db.Users.AddRange(AdultUser("owner"), optedOut, optedIn);

            db.Images.AddRange(
                CreateImage(10, "owner", "owner/10.webp", r2),
                CreateImage(11, "owner", "owner/11.webp", r2));

            var r18Post = new Post {
                Id = 100,
                UserId = "owner",
                FandomId = 1,
                Subject = "R-18",
                Body = "secret",
                IsPublic = true,
                IsSexual = true
            };
            r18Post.PostImages.Add(new PostImage { PostId = 100, ImageId = 10, DisplayOrder = 0 });

            var publicPost = new Post {
                Id = 101,
                UserId = "owner",
                FandomId = 1,
                Subject = "Public",
                Body = "hello",
                IsPublic = true
            };
            publicPost.PostImages.Add(new PostImage { PostId = 101, ImageId = 11, DisplayOrder = 0 });

            db.Posts.AddRange(r18Post, publicPost);
            await db.SaveChangesAsync();

            Assert.IsType<UnauthorizedResult>(await Controller(db, r2).File(10));
            Assert.IsType<ForbidResult>(await Controller(db, r2, "optedOut").File(10));
            Assert.IsType<FileStreamResult>(await Controller(db, r2, "optedIn").File(10));
            Assert.IsType<FileStreamResult>(await Controller(db, r2).File(11));
        }

        [Fact]
        public async Task File_DeniesWithdrawnUserAvatarAndDeletedCommentImage() {
            await using var db = CreateDatabase();
            var r2 = new FakeR2();
            var withdrawn = AdultUser("withdrawn");
            withdrawn.IsWithdrawn = true;
            withdrawn.IsProfilePublic = true;
            withdrawn.ActiveAvatarImageId = 30;
            db.Users.AddRange(withdrawn, AdultUser("owner"), AdultUser("viewer"));

            db.Images.AddRange(
                CreateImage(30, "withdrawn", "withdrawn/30.webp", r2),
                CreateImage(31, "owner", "owner/31.webp", r2));

            db.Posts.Add(new Post {
                Id = 200,
                UserId = "owner",
                FandomId = 1,
                Subject = "Public",
                Body = "body",
                IsPublic = true
            });
            var deletedComment = new Comment {
                Id = 300,
                DocId = 200,
                UserId = "owner",
                Number = 1,
                Text = string.Empty,
                IsDeleted = true
            };
            deletedComment.CommentImages.Add(new CommentImage { CommentId = 300, ImageId = 31 });
            db.Comments.Add(deletedComment);
            await db.SaveChangesAsync();

            Assert.IsType<ForbidResult>(await Controller(db, r2, "viewer").File(30));
            Assert.IsType<ForbidResult>(await Controller(db, r2, "viewer").File(31));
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

        private static Image CreateImage(long id, string userId, string key, FakeR2 r2) {
            r2.Files[key] = [1, 2, 3, 4];
            return new Image {
                Id = id,
                UserId = userId,
                Name = $"{id}.webp",
                StorageKey = key,
                ContentType = "image/webp",
                FileSize = 4
            };
        }

        private static ImageController Controller(ApplicationDbContext db, FakeR2 r2, string? viewerId = null) {
            var httpContext = new DefaultHttpContext();
            if (viewerId != null) {
                httpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, viewerId)], "test"));
            }
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var userManager = new UserManager<ApplicationUser>(
                new StubUserStore(), null!, null!, null!, null!, null!, null!, null!, NullLogger<UserManager<ApplicationUser>>.Instance);
            return new ImageController(db, r2, new StubImageProcessingService(), userManager, new PassThroughLocalizer()) {
                ControllerContext = new ControllerContext(actionContext)
            };
        }

        private sealed class FakeR2 : IR2StorageService {
            public Dictionary<string, byte[]> Files { get; } = new();
            public Task<string> UploadFileAsync(Stream stream, string key, string contentType = "image/webp", CancellationToken cancellationToken = default) => Task.FromResult(key);
            public Task<(Stream Stream, string ContentType)?> GetFileAsync(string key, CancellationToken cancellationToken = default) =>
                Files.TryGetValue(key, out var bytes)
                    ? Task.FromResult<(Stream, string)?>((new MemoryStream(bytes), "image/webp"))
                    : Task.FromResult<(Stream, string)?>(null);
            public Task<(bool Found, long BytesWritten, bool ExceededLimit)> CopyFileToStreamAsync(string key, Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default) => Task.FromResult((false, 0L, false));
            public Task<string> GetPreSignedDownloadUrlAsync(string key, TimeSpan expiry, string? downloadFileName = null, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
            public Task<bool> DeleteFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Files.Remove(key));
            public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class StubUserStore : IUserStore<ApplicationUser> {
            public void Dispose() { }
            public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
            public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
            public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
            public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
            public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
            public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
            public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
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
    }
}
