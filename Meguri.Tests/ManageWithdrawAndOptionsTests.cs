using System.Security.Claims;
using System.Text.Encodings.Web;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Manage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meguri.Tests {
    public class ManageWithdrawAndOptionsTests {
        [Fact]
        public async Task Options_PostForcesShowSexualAndShowViolenceFalseForMinor() {
            await using var db = CreateDatabase();
            var minor = new ApplicationUser {
                Id = "minor",
                UserName = "MinorUser",
                DateOfBirth = DateOnly.FromDateTime(DateTime.UtcNow),
                ShowSexual = true,
                ShowViolence = true
            };
            db.Users.Add(minor);
            await db.SaveChangesAsync();

            var r2 = new FakeR2();
            var controller = CreateController(db, minor, r2, out _);

            var result = await controller.Options(new OptionsViewModel {
                Culture = "ja",
                ColorMode = "dark",
                ShowSexual = true,
                ShowViolence = true,
                NotifyMessages = true,
                NotifyReplies = true,
                NotifyReactions = true
            });

            Assert.IsType<RedirectToActionResult>(result);
            Assert.False(minor.ShowSexual);
            Assert.False(minor.ShowViolence);
        }

        [Fact]
        public async Task Options_PostAllowsAdultToEnableShowSexualAndShowViolence() {
            await using var db = CreateDatabase();
            var adult = new ApplicationUser {
                Id = "adult",
                UserName = "AdultUser",
                DateOfBirth = new DateOnly(1990, 1, 1),
                ShowSexual = false,
                ShowViolence = false
            };
            db.Users.Add(adult);
            await db.SaveChangesAsync();

            var r2 = new FakeR2();
            var controller = CreateController(db, adult, r2, out _);

            var result = await controller.Options(new OptionsViewModel {
                Culture = "en",
                ColorMode = "light",
                ShowSexual = true,
                ShowViolence = true,
                NotifyMessages = false,
                NotifyReplies = true,
                NotifyReactions = false
            });

            Assert.IsType<RedirectToActionResult>(result);
            Assert.True(adult.ShowSexual);
            Assert.True(adult.ShowViolence);
            Assert.False(adult.NotifyMessages);
            Assert.False(adult.NotifyReactions);
        }

        [Fact]
        public async Task Withdraw_AnonymizesAccountClearsAvatarReleasesEmailAndDeletesPostsAndStorage() {
            await using var db = CreateDatabase();
            db.Fandoms.Add(new Fandom { Id = 1, Name = "創作" });
            var user = new ApplicationUser {
                Id = "u1",
                UserName = "KeepDisplayName",
                NormalizedUserName = "KEEPDISPLAYNAME",
                Email = "u1@example.com",
                NormalizedEmail = "U1@EXAMPLE.COM",
                EmailConfirmed = true,
                PasswordHash = "HASH",
                Bio = "Personal bio",
                ExternalUrls = "https://example.com",
                IsProfilePublic = true,
                ShowSexual = true,
                ShowViolence = true,
                ActiveAvatarImageId = 10,
                HeaderImageId = 11,
                DateOfBirth = new DateOnly(1992, 5, 1)
            };
            db.Users.Add(user);

            var r2 = new FakeR2();
            r2.Files["u1/avatar.webp"] = [1, 2, 3];
            r2.Files["u1/header.webp"] = [4, 5, 6];
            r2.Files["backups/u1/archive.zip"] = [7, 8, 9];

            db.Images.AddRange(
                new Image { Id = 10, UserId = "u1", Name = "avatar.webp", StorageKey = "u1/avatar.webp", ContentType = "image/webp", FileSize = 3 },
                new Image { Id = 11, UserId = "u1", Name = "header.webp", StorageKey = "u1/header.webp", ContentType = "image/webp", FileSize = 3 });
            db.Posts.Add(new Post { Id = 50, UserId = "u1", FandomId = 1, Subject = "My Post", Body = "Body" });
            db.BackupRequests.Add(new BackupRequest {
                Id = Guid.NewGuid(),
                UserId = "u1",
                Status = BackupRequestStatus.Completed,
                ArchiveStorageKey = "backups/u1/archive.zip",
                RequestedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            var controller = CreateController(db, user, r2, out var signInManager, hasPassword: true, validPassword: "correct-password");

            var result = await controller.Withdraw(new WithdrawViewModel { Password = "correct-password" });

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);
            Assert.Equal("Home", redirect.ControllerName);

            Assert.True(user.IsWithdrawn);
            Assert.Equal("KeepDisplayName", user.UserName);
            Assert.Null(user.Email);
            Assert.Null(user.NormalizedEmail);
            Assert.False(user.EmailConfirmed);
            Assert.Null(user.PasswordHash);
            Assert.Null(user.ActiveAvatarImageId);
            Assert.Null(user.HeaderImageId);
            Assert.False(user.IsProfilePublic);
            Assert.False(user.ShowSexual);
            Assert.False(user.ShowViolence);
            Assert.Equal(string.Empty, user.Bio);
            Assert.Equal(string.Empty, user.ExternalUrls);
            Assert.Equal(DateTimeOffset.MaxValue, user.LockoutEnd);
            Assert.True(signInManager.SignedOut);

            Assert.Empty(await db.Posts.ToListAsync());
            Assert.Empty(await db.Images.ToListAsync());
            Assert.Empty(r2.Files);
            Assert.Contains("u1/", r2.DeletedPrefixes);
            Assert.Contains("backups/u1/", r2.DeletedPrefixes);

            var backup = await db.BackupRequests.SingleAsync();
            Assert.Equal(BackupRequestStatus.Cancelled, backup.Status);
            Assert.Null(backup.ArchiveStorageKey);
        }

        private static ApplicationDbContext CreateDatabase() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static ManageController CreateController(
            ApplicationDbContext db,
            ApplicationUser user,
            FakeR2 r2,
            out FakeSignInManager signInManager,
            bool hasPassword = false,
            string? validPassword = null) {
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id)], "test"))
            };
            var userManager = new FakeUserManager(db, user, hasPassword, validPassword);
            signInManager = new FakeSignInManager(userManager, httpContext);
            var controller = new ManageController(
                userManager,
                signInManager,
                new StubEmailSender(),
                NullLogger<ManageController>.Instance,
                UrlEncoder.Default,
                new PassThroughLocalizer(),
                db,
                r2,
                new StubImageProcessingService(),
                Options.Create(new BackupConf()));
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            controller.TempData = new TempDataDictionary(httpContext, new StubTempDataProvider());
            return controller;
        }

        private sealed class FakeUserManager(ApplicationDbContext db, ApplicationUser user, bool hasPassword, string? validPassword)
            : UserManager<ApplicationUser>(new StubUserStore(), null!, null!, null!, null!, null!, null!, null!, NullLogger<UserManager<ApplicationUser>>.Instance) {
            public override Task<ApplicationUser?> GetUserAsync(ClaimsPrincipal principal) => Task.FromResult<ApplicationUser?>(user);
            public override Task<bool> HasPasswordAsync(ApplicationUser u) => Task.FromResult(hasPassword);
            public override Task<bool> CheckPasswordAsync(ApplicationUser u, string password) => Task.FromResult(password == validPassword);
            public override async Task<IdentityResult> UpdateAsync(ApplicationUser u) {
                db.Users.Update(u);
                await db.SaveChangesAsync();
                return IdentityResult.Success;
            }
            public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser u) => Task.FromResult<IList<UserLoginInfo>>([]);
            public override Task<IList<Claim>> GetClaimsAsync(ApplicationUser u) => Task.FromResult<IList<Claim>>([]);
            public override Task<IList<string>> GetRolesAsync(ApplicationUser u) => Task.FromResult<IList<string>>([]);
            public override Task<IdentityResult> RemoveAuthenticationTokenAsync(ApplicationUser u, string loginProvider, string tokenName) => Task.FromResult(IdentityResult.Success);
            public override Task<IdentityResult> UpdateSecurityStampAsync(ApplicationUser u) => Task.FromResult(IdentityResult.Success);
        }

        private sealed class FakeSignInManager(UserManager<ApplicationUser> userManager, HttpContext httpContext)
            : SignInManager<ApplicationUser>(userManager, new HttpContextAccessor { HttpContext = httpContext }, new StubClaimsFactory(), null!, NullLogger<SignInManager<ApplicationUser>>.Instance, null!, null!) {
            public bool SignedOut { get; private set; }
            public override Task SignOutAsync() {
                SignedOut = true;
                return Task.CompletedTask;
            }
        }

        private sealed class StubClaimsFactory : IUserClaimsPrincipalFactory<ApplicationUser> {
            public Task<ClaimsPrincipal> CreateAsync(ApplicationUser user) => Task.FromResult(new ClaimsPrincipal());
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

        private sealed class FakeR2 : IR2StorageService {
            public Dictionary<string, byte[]> Files { get; } = new();
            public List<string> DeletedPrefixes { get; } = new();
            public Task<string> UploadFileAsync(Stream stream, string key, string contentType = "image/webp", CancellationToken cancellationToken = default) => Task.FromResult(key);
            public Task<(Stream Stream, string ContentType)?> GetFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<(Stream, string)?>(null);
            public Task<(bool Found, long BytesWritten, bool ExceededLimit)> CopyFileToStreamAsync(string key, Stream destination, long? maxBytes = null, CancellationToken cancellationToken = default) => Task.FromResult((false, 0L, false));
            public Task<string> GetPreSignedDownloadUrlAsync(string key, TimeSpan expiry, string? downloadFileName = null, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
            public Task<bool> DeleteFileAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Files.Remove(key));
            public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) {
                DeletedPrefixes.Add(prefix);
                foreach (var k in Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) {
                    Files.Remove(k);
                }
                return Task.CompletedTask;
            }
        }

        private sealed class StubEmailSender : IAppEmailSender {
            public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) => Task.CompletedTask;
            public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) => Task.CompletedTask;
            public Task SendAlreadyRegisteredNoticeAsync(string email, string loginLink, string forgotPasswordLink) => Task.CompletedTask;
            public Task SendEmailChangeConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendBackupReadyAsync(ApplicationUser user, string backupPageUrl, DateTime expiresAt, bool isTruncated = false) => Task.CompletedTask;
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
