using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Message;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meguri.Tests {
    public class MessageControllerTests {
        [Fact]
        public async Task DetailsAndSendMessage_ForbidNonMemberOfConversation() {
            await using var db = CreateDatabase();
            db.Users.AddRange(User("alice", "Alice"), User("bob", "Bob"), User("intruder", "Intruder"));
            var conv = new Conversation { Id = 10, Title = "Private" };
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = "alice" });
            conv.Members.Add(new ConversationMember { ConversationId = 10, UserId = "bob" });
            conv.Messages.Add(new Message { Id = 100, ConversationId = 10, SenderId = "alice", Body = "Secret" });
            db.Conversations.Add(conv);
            await db.SaveChangesAsync();

            var controller = Controller(db, "intruder");

            Assert.IsType<ForbidResult>(await controller.Details(10, null, null, null));
            Assert.IsType<ForbidResult>(await controller.SendMessage(10, null, "hijack", null));
            Assert.Single(await db.Messages.ToListAsync());
        }

        [Fact]
        public async Task Create_RejectsWithdrawnAndSuspendedRecipients() {
            await using var db = CreateDatabase();
            var withdrawn = User("withdrawn", "GoneUser");
            withdrawn.IsWithdrawn = true;
            var suspended = User("suspended", "BannedUser");
            suspended.IsSuspended = true;
            db.Users.AddRange(User("sender", "Sender"), withdrawn, suspended);
            await db.SaveChangesAsync();

            var controller = Controller(db, "sender");

            var withdrawnResult = Assert.IsType<ViewResult>(await controller.Create(new CreateConversationViewModel {
                SelectedUserIds = ["withdrawn"],
                InitialMessage = "Hello?"
            }));
            Assert.False(controller.ModelState.IsValid);
            Assert.True(controller.ModelState.ContainsKey("SelectedUserIds"));
            Assert.Empty(await db.Conversations.ToListAsync());

            var controller2 = Controller(db, "sender");
            var suspendedResult = Assert.IsType<ViewResult>(await controller2.Create(new CreateConversationViewModel {
                SelectedUserIds = ["suspended"],
                InitialMessage = "Hello?"
            }));
            Assert.NotNull(suspendedResult);
            Assert.False(controller2.ModelState.IsValid);
            Assert.Empty(await db.Conversations.ToListAsync());
        }

        [Fact]
        public async Task SearchUsers_ExcludesSelfWithdrawnAndSuspendedUsers() {
            await using var db = CreateDatabase();
            var withdrawn = User("withdrawn", "TestWithdrawn");
            withdrawn.IsWithdrawn = true;
            var suspended = User("suspended", "TestSuspended");
            suspended.IsSuspended = true;
            db.Users.AddRange(
                User("sender", "TestSender"),
                User("active", "TestActive"),
                withdrawn,
                suspended);
            await db.SaveChangesAsync();

            var json = Assert.IsType<JsonResult>(await Controller(db, "sender").SearchUsers("Test"));
            var items = Assert.IsAssignableFrom<IEnumerable<RecipientUserItemViewModel>>(json.Value).ToList();

            var single = Assert.Single(items);
            Assert.Equal("active", single.Id);
        }

        private static ApplicationDbContext CreateDatabase() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static ApplicationUser User(string id, string userName) => new() {
            Id = id,
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            DateOfBirth = new DateOnly(1995, 1, 1)
        };

        private static MessageController Controller(ApplicationDbContext db, string currentUserId) {
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, currentUserId)], "test"))
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var userStore = new UserStore<ApplicationUser, IdentityRole, ApplicationDbContext>(db);
            var userManager = new UserManager<ApplicationUser>(
                userStore,
                Options.Create(new IdentityOptions()),
                new PasswordHasher<ApplicationUser>(),
                [],
                [],
                new UpperInvariantLookupNormalizer(),
                new IdentityErrorDescriber(),
                null!,
                NullLogger<UserManager<ApplicationUser>>.Instance);

            return new MessageController(
                db,
                userManager,
                new StubR2StorageService(),
                new StubImageProcessingService(),
                new MarkdownService(),
                new PassThroughLocalizer()) {
                ControllerContext = new ControllerContext(actionContext),
                TempData = new TempDataDictionary(httpContext, new StubTempDataProvider())
            };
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
