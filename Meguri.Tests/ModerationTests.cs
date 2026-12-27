using System.Reflection;
using System.Security.Claims;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Account;
using Meguri.ViewModels.Moderation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meguri.Tests {
    public class ModerationTests {
        [Fact]
        public async Task ModerationRoleService_AssignsAdminRoleOnlyToConfiguredUsers() {
            using var sp = BuildIdentityServiceProvider(out var db, ["OperatorUser"]);
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var roleService = sp.GetRequiredService<IModerationRoleService>();

            var adminCandidate = new ApplicationUser { Id = "admin1", UserName = "operatoruser", DateOfBirth = new DateOnly(1990, 1, 1) };
            var normalUser = new ApplicationUser { Id = "user1", UserName = "RegularUser", DateOfBirth = new DateOnly(1995, 1, 1) };
            Assert.True((await userManager.CreateAsync(adminCandidate, "ValidPass123!")).Succeeded);
            Assert.True((await userManager.CreateAsync(normalUser, "ValidPass123!")).Succeeded);

            await roleService.EnsureAdminRolesOnStartupAsync();

            Assert.True(await userManager.IsInRoleAsync(adminCandidate, ModerationConf.AdminRoleName));
            Assert.False(await userManager.IsInRoleAsync(normalUser, ModerationConf.AdminRoleName));
        }

        [Fact]
        public async Task ReportCreate_SavesReportBlocksDuplicatesSelfReportAndInaccessiblePost() {
            await using var db = CreateDatabase();
            var owner = new ApplicationUser { Id = "owner", UserName = "Owner", IsProfilePublic = true, DateOfBirth = new DateOnly(1990, 1, 1) };
            var reporter = new ApplicationUser { Id = "reporter", UserName = "Reporter", DateOfBirth = new DateOnly(1995, 1, 1), ShowSexual = false };
            db.Users.AddRange(owner, reporter);
            db.Posts.AddRange(
                new Post { Id = 1, UserId = "owner", FandomId = 1, Subject = "Spam Post", Body = "Buy now", IsPublic = true },
                new Post { Id = 2, UserId = "owner", FandomId = 1, Subject = "R18 Post", Body = "Adult", IsPublic = true, IsSexual = true },
                new Post { Id = 3, UserId = "reporter", FandomId = 1, Subject = "My Post", Body = "Self", IsPublic = true });
            await db.SaveChangesAsync();

            // 1. 閲覧可能な投稿への通報作成
            var controller = CreateReportController(db, "reporter");
            var createResult = await controller.Create(new ReportCreateViewModel {
                TargetType = ModerationTargetType.Post,
                TargetId = "1",
                Reason = ModerationReportReason.Spam,
                Details = "Spam link",
                ReturnUrl = "/Post/Details/1"
            });
            var redirect = Assert.IsType<RedirectResult>(createResult);
            Assert.Equal("/Post/Details/1", redirect.Url);
            Assert.Single(await db.ModerationReports.ToListAsync());

            // 2. 同一対象の未対応重複通報は新規レコードを作らず、外部returnUrlも遮断する
            var dupController = CreateReportController(db, "reporter");
            var dupRedirect = Assert.IsType<RedirectResult>(await dupController.Create(new ReportCreateViewModel {
                TargetType = ModerationTargetType.Post,
                TargetId = "1",
                Reason = ModerationReportReason.Harassment,
                ReturnUrl = "https://evil.example/phish"
            }));
            Assert.Equal("/Post/Details/1", dupRedirect.Url);
            Assert.Single(await db.ModerationReports.ToListAsync());

            // 3. 自己通報拒否（レコード追加なし）
            var selfController = CreateReportController(db, "reporter");
            var selfRedirect = Assert.IsType<RedirectResult>(await selfController.Create(new ReportCreateViewModel {
                TargetType = ModerationTargetType.Post,
                TargetId = "3",
                Reason = ModerationReportReason.Other
            }));
            Assert.Equal("/Post/Details/3", selfRedirect.Url);
            Assert.Equal("Report_CannotReportSelf", selfController.TempData["ModerationNotice"]);
            Assert.Single(await db.ModerationReports.ToListAsync());

            // 4. ゾーニング閲覧権限のないR-18投稿への通報拒否
            var zoningController = CreateReportController(db, "reporter");
            Assert.IsType<ForbidResult>(await zoningController.Create(new ReportCreateViewModel {
                TargetType = ModerationTargetType.Post,
                TargetId = "2",
                Reason = ModerationReportReason.ZoningViolation
            }));
            Assert.Single(await db.ModerationReports.ToListAsync());
        }

        [Fact]
        public void ModerationController_RequiresAdminRoleAttribute() {
            var authorize = typeof(ModerationController).GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.Equal(ModerationConf.AdminRoleName, authorize!.Roles);
        }

        [Fact]
        public async Task SuspendUser_SuspendsAccountLocksOutUpdatesStampResolvesReportsAndProtectsAdmins() {
            using var sp = BuildIdentityServiceProvider(out var db, ["AdminOne", "AdminTwo"]);
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var roleService = sp.GetRequiredService<IModerationRoleService>();

            var admin1 = new ApplicationUser { Id = "admin1", UserName = "AdminOne", DateOfBirth = new DateOnly(1990, 1, 1) };
            var admin2 = new ApplicationUser { Id = "admin2", UserName = "AdminTwo", DateOfBirth = new DateOnly(1990, 1, 1) };
            var target = new ApplicationUser { Id = "bad1", UserName = "BadActor", DateOfBirth = new DateOnly(1995, 1, 1) };
            Assert.True((await userManager.CreateAsync(admin1, "ValidPass123!")).Succeeded);
            Assert.True((await userManager.CreateAsync(admin2, "ValidPass123!")).Succeeded);
            Assert.True((await userManager.CreateAsync(target, "ValidPass123!")).Succeeded);
            await roleService.EnsureAdminRolesOnStartupAsync();

            var originalStamp = target.SecurityStamp;
            db.ModerationReports.Add(new ModerationReport {
                Id = 10,
                ReporterUserId = "admin1",
                TargetType = ModerationTargetType.User,
                TargetId = "bad1",
                TargetUrl = "/Profile/BadActor",
                TargetUserId = "bad1",
                Reason = ModerationReportReason.Spam,
                Status = ModerationReportStatus.Open
            });
            await db.SaveChangesAsync();

            var controller = CreateModerationController(db, userManager, "admin1");

            // 自分自身および他Adminの凍結は拒否される
            await controller.SuspendUser("admin1", null);
            await controller.SuspendUser("admin2", null);
            Assert.False((await userManager.FindByIdAsync("admin1"))!.IsSuspended);
            Assert.False((await userManager.FindByIdAsync("admin2"))!.IsSuspended);

            // 一般ユーザーの凍結実行（外部returnUrlは遮断してローカルのプロフィールURLへ遷移）
            var suspendResult = Assert.IsType<RedirectResult>(await controller.SuspendUser("bad1", "https://evil.example"));
            Assert.Equal("/Profile/BadActor", suspendResult.Url);

            var updatedTarget = await userManager.FindByIdAsync("bad1");
            Assert.NotNull(updatedTarget);
            Assert.True(updatedTarget!.IsSuspended);
            Assert.NotNull(updatedTarget.SuspendedAt);
            Assert.Equal(DateTimeOffset.MaxValue, updatedTarget.LockoutEnd);
            Assert.NotEqual(originalStamp, updatedTarget.SecurityStamp);

            // 通報ステータス更新
            var statusResult = await controller.UpdateReportStatus(10, ModerationReportStatus.Resolved);
            Assert.IsType<RedirectToActionResult>(statusResult);
            var resolvedReport = await db.ModerationReports.SingleAsync(r => r.Id == 10);
            Assert.Equal(ModerationReportStatus.Resolved, resolvedReport.Status);
            Assert.Equal("admin1", resolvedReport.ResolvedByUserId);
            Assert.NotNull(resolvedReport.ResolvedAt);

            // 凍結解除
            await controller.UnsuspendUser("bad1", "/Moderation");
            var unsuspended = await userManager.FindByIdAsync("bad1");
            Assert.False(unsuspended!.IsSuspended);
            Assert.Null(unsuspended.SuspendedAt);
            Assert.Null(unsuspended.LockoutEnd);
        }

        [Fact]
        public async Task AccountController_BlocksSuspendedUserLoginAndForgotPassword() {
            using var sp = BuildIdentityServiceProvider(out var db, []);
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var suspended = new ApplicationUser {
                Id = "sus1",
                UserName = "SuspendedUser",
                Email = "suspended@example.com",
                EmailConfirmed = true,
                IsSuspended = true,
                DateOfBirth = new DateOnly(1995, 1, 1)
            };
            Assert.True((await userManager.CreateAsync(suspended, "ValidPass123!")).Succeeded);

            var emailSender = new RecordingEmailSender();
            var httpContext = new DefaultHttpContext();
            var signInManager = new TrackingSignInManager(userManager, httpContext);
            var controller = new AccountController(
                userManager,
                signInManager,
                emailSender,
                NullLogger<AccountController>.Instance,
                db,
                new PassThroughLocalizer(),
                new AllowTurnstileService()) {
                ControllerContext = new ControllerContext { HttpContext = httpContext },
                TempData = new TempDataDictionary(httpContext, new StubTempDataProvider())
            };

            var loginResult = await controller.Login(new LoginViewModel {
                UserName = "SuspendedUser",
                Password = "ValidPass123!"
            }, "token", string.Empty);

            var lockoutRedirect = Assert.IsType<RedirectToActionResult>(loginResult);
            Assert.Equal(nameof(AccountController.Lockout), lockoutRedirect.ActionName);
            Assert.False(signInManager.PasswordSignInCalled);

            var forgotResult = await controller.ForgotPassword(new ForgotPasswordViewModel {
                Email = "suspended@example.com"
            }, "token");
            var forgotRedirect = Assert.IsType<RedirectToActionResult>(forgotResult);
            Assert.Equal(nameof(AccountController.ForgotPasswordConfirmation), forgotRedirect.ActionName);
            Assert.False(emailSender.ResetSent);
        }

        private static ApplicationDbContext CreateDatabase() {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.Fandoms.Add(new Fandom { Id = 1, Name = "創作" });
            db.SaveChanges();
            return db;
        }

        private static ServiceProvider BuildIdentityServiceProvider(out ApplicationDbContext db, string[] adminUserNames) {
            var services = new ServiceCollection();
            var dbName = Guid.NewGuid().ToString();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(opt => opt.UseInMemoryDatabase(dbName));
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            services.Configure<ModerationConf>(opt => opt.AdminUserNames = adminUserNames);
            services.AddScoped<IModerationRoleService, ModerationRoleService>();
            var sp = services.BuildServiceProvider();
            db = sp.GetRequiredService<ApplicationDbContext>();
            db.Fandoms.Add(new Fandom { Id = 1, Name = "創作" });
            db.SaveChanges();
            return sp;
        }

        private static ReportController CreateReportController(ApplicationDbContext db, string userId) {
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"))
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new ReportController(db, new PassThroughLocalizer()) {
                ControllerContext = new ControllerContext(actionContext),
                Url = new LocalCheckUrlHelper(actionContext),
                TempData = new TempDataDictionary(httpContext, new StubTempDataProvider())
            };
        }

        private static ModerationController CreateModerationController(ApplicationDbContext db, UserManager<ApplicationUser> userManager, string adminUserId) {
            var httpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim(ClaimTypes.NameIdentifier, adminUserId),
                    new Claim(ClaimTypes.Role, ModerationConf.AdminRoleName)
                ], "test"))
            };
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            return new ModerationController(db, userManager, new PassThroughLocalizer()) {
                ControllerContext = new ControllerContext(actionContext),
                Url = new LocalCheckUrlHelper(actionContext),
                TempData = new TempDataDictionary(httpContext, new StubTempDataProvider())
            };
        }

        private sealed class TrackingSignInManager(UserManager<ApplicationUser> userManager, HttpContext httpContext)
            : SignInManager<ApplicationUser>(userManager, new HttpContextAccessor { HttpContext = httpContext }, new StubClaimsFactory(), null!, NullLogger<SignInManager<ApplicationUser>>.Instance, null!, null!) {
            public bool PasswordSignInCalled { get; private set; }
            public override Task<Microsoft.AspNetCore.Identity.SignInResult> PasswordSignInAsync(string userName, string password, bool isPersistent, bool lockoutOnFailure) {
                PasswordSignInCalled = true;
                return Task.FromResult(Microsoft.AspNetCore.Identity.SignInResult.Success);
            }
            public override Task<Microsoft.AspNetCore.Identity.SignInResult> PasswordSignInAsync(ApplicationUser user, string password, bool isPersistent, bool lockoutOnFailure) {
                PasswordSignInCalled = true;
                return Task.FromResult(Microsoft.AspNetCore.Identity.SignInResult.Success);
            }
        }

        private sealed class StubClaimsFactory : IUserClaimsPrincipalFactory<ApplicationUser> {
            public Task<ClaimsPrincipal> CreateAsync(ApplicationUser user) => Task.FromResult(new ClaimsPrincipal());
        }

        private sealed class AllowTurnstileService : ITurnstileService {
            public Task<bool> VerifyAsync(string? token, string expectedAction, string? remoteIp = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        }

        private sealed class RecordingEmailSender : IAppEmailSender {
            public bool ResetSent { get; private set; }
            public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) {
                ResetSent = true;
                return Task.CompletedTask;
            }
            public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) => Task.CompletedTask;
            public Task SendAlreadyRegisteredNoticeAsync(string email, string loginLink, string forgotPasswordLink) => Task.CompletedTask;
            public Task SendEmailChangeConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendBackupReadyAsync(ApplicationUser user, string backupPageUrl, DateTime expiresAt, bool isTruncated = false) => Task.CompletedTask;
        }

        private sealed class LocalCheckUrlHelper(ActionContext context) : IUrlHelper {
            public ActionContext ActionContext { get; } = context;
            public string? Action(UrlActionContext actionContext) => "/";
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

        private sealed class StubTempDataProvider : ITempDataProvider {
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
        }
    }
}
