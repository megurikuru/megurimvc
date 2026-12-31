using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Meguri.Controllers;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Account;
using Meguri.ViewModels.Moderation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Meguri.Tests {
    public class LoggingAndAuditTests {
        [Fact]
        public async Task EmailSender_LogsPurposeAndUserIdWithoutPlaintextEmail_OnSuccessAndFailure() {
            var logProvider = new RecordingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logProvider));
            var logger = loggerFactory.CreateLogger<EmailSender>();
            var options = Options.Create(new SMTPServerConf {
                HostName = "smtp.example.invalid",
                Port = 465,
                Account = "noreply@example.com",
                FromName = "meguri"
            });

            var user = new ApplicationUser { Id = "user-42", UserName = "creator42", Email = "secret.recipient@example.com" };

            var successSender = new StubEmailSender(options, logger, new PassThroughLocalizer(), shouldThrow: false);
            await successSender.SendConfirmationLinkAsync(user, "secret.recipient@example.com", "https://meguri.fans/Confirm?code=secretToken999");

            var infoEntry = Assert.Single(logProvider.Entries);
            Assert.Equal(LogLevel.Information, infoEntry.Level);
            Assert.Contains("ConfirmAccount", infoEntry.Message);
            Assert.Contains("user-42", infoEntry.Message);
            Assert.DoesNotContain("secret.recipient@example.com", infoEntry.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secretToken999", infoEntry.Message, StringComparison.OrdinalIgnoreCase);

            logProvider.Entries.Clear();

            var failingSender = new StubEmailSender(options, logger, new PassThroughLocalizer(), shouldThrow: true);
            await failingSender.SendPasswordResetLinkAsync(user, "secret.recipient@example.com", "https://meguri.fans/Reset?code=resetSecret888");

            var errorEntry = Assert.Single(logProvider.Entries);
            Assert.Equal(LogLevel.Error, errorEntry.Level);
            Assert.NotNull(errorEntry.Exception);
            Assert.Contains("ResetPassword", errorEntry.Message);
            Assert.Contains("user-42", errorEntry.Message);
            Assert.DoesNotContain("secret.recipient@example.com", errorEntry.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("resetSecret888", errorEntry.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ClientConnectionMetadata_AcceptsClientPortOnlyFromTrustedProxy_AndStripsQueryString() {
            var trustedProxies = ClientConnectionMetadata.ParseTrustedProxies(["127.0.0.1", "::1"]);

            // 1. 信頼済みプロキシ（IPv4射影IPv6表記を含む）からの X-Client-Port は採用し、クエリ文字列は除去する
            var proxiedContext = new DefaultHttpContext { TraceIdentifier = "trace-proxied-1" };
            proxiedContext.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
            proxiedContext.Connection.RemotePort = 49152;
            proxiedContext.Request.Path = "/Account/ConfirmEmailChange";
            proxiedContext.Request.QueryString = new QueryString("?userId=u1&email=secret@example.com&code=secretCode");
            proxiedContext.Request.Headers[ClientConnectionMetadata.ClientPortHeaderName] = "54321";

            ClientConnectionMetadata.CaptureBeforeForwardedHeaders(proxiedContext, trustedProxies);
            // UseForwardedHeaders 相当で実クライアントIPに書き換わった状態を再現
            proxiedContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.24");

            var proxiedEndpoint = ClientConnectionMetadata.GetEndpointInfo(proxiedContext);
            Assert.Equal("198.51.100.24", proxiedEndpoint.RemoteIp);
            Assert.Equal(54321, proxiedEndpoint.RemotePort);
            Assert.Equal("/Account/ConfirmEmailChange", proxiedEndpoint.Path);
            Assert.DoesNotContain("secret@example.com", proxiedEndpoint.Path);
            Assert.Equal("trace-proxied-1", proxiedEndpoint.TraceId);

            // 2. 信頼済みプロキシ経由だが X-Client-Port が未設定の場合、Apache のローカルエフェメラルポートを誤記録せず null とする
            var proxyNoHeaderContext = new DefaultHttpContext();
            proxyNoHeaderContext.Connection.RemoteIpAddress = IPAddress.Loopback;
            proxyNoHeaderContext.Connection.RemotePort = 49999;
            ClientConnectionMetadata.CaptureBeforeForwardedHeaders(proxyNoHeaderContext, trustedProxies);
            Assert.Null(ClientConnectionMetadata.GetEndpointInfo(proxyNoHeaderContext).RemotePort);

            // 3. 信頼外クライアントからの直接接続では偽装 X-Client-Port を無視し、実 TCP ポートを採用する
            var untrustedContext = new DefaultHttpContext();
            untrustedContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.55");
            untrustedContext.Connection.RemotePort = 61000;
            untrustedContext.Request.Headers[ClientConnectionMetadata.ClientPortHeaderName] = "12345";
            ClientConnectionMetadata.CaptureBeforeForwardedHeaders(untrustedContext, trustedProxies);

            var untrustedEndpoint = ClientConnectionMetadata.GetEndpointInfo(untrustedContext);
            Assert.Equal("203.0.113.55", untrustedEndpoint.RemoteIp);
            Assert.Equal(61000, untrustedEndpoint.RemotePort);
        }

        [Fact]
        public void AuditLogger_WritesDailyJsonl_RotatesByUtcDate_AndDeletesExpiredFiles() {
            var tempDir = Path.Combine(Path.GetTempPath(), $"meguri-audit-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try {
                var expiredJsonl = Path.Combine(tempDir, "audit-20251201.jsonl");
                var expiredGz = Path.Combine(tempDir, "audit-20251202.jsonl.gz");
                var recentJsonl = Path.Combine(tempDir, "audit-20260301.jsonl");
                File.WriteAllText(expiredJsonl, "{}\n");
                File.WriteAllText(expiredGz, "gz");
                File.WriteAllText(recentJsonl, "{}\n");

                var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 4, 19, 23, 59, 58, TimeSpan.Zero));
                var logProvider = new RecordingLoggerProvider();
                using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logProvider));
                var options = Options.Create(new AuditLogConf {
                    Enabled = true,
                    Directory = tempDir,
                    RetentionDays = 90,
                    RateLimitLogWindowSeconds = 60
                });

                var httpContext = new DefaultHttpContext { TraceIdentifier = "trace-abc" };
                httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.77");
                httpContext.Connection.RemotePort = 51234;
                httpContext.Request.Path = "/Post/Create";

                using (var rawAuditLogger = new AuditLogger(loggerFactory, options, timeProvider)) {
                    IAuditLogger auditLogger = rawAuditLogger;
                    auditLogger.LogContentMutation(httpContext, "PostCreated", "user-1", "Post", "101", "FandomId=1");

                    timeProvider.Advance(TimeSpan.FromSeconds(5)); // 2026-04-20 00:00:03 UTC
                    auditLogger.LogModeration(httpContext, "UserSuspended", "admin-1", "User", "user-9", level: LogLevel.Warning);
                }

                Assert.False(File.Exists(expiredJsonl));
                Assert.False(File.Exists(expiredGz));
                Assert.True(File.Exists(recentJsonl));

                var day1File = Path.Combine(tempDir, "audit-20260419.jsonl");
                var day2File = Path.Combine(tempDir, "audit-20260420.jsonl");
                Assert.True(File.Exists(day1File));
                Assert.True(File.Exists(day2File));

                var day1Record = JsonSerializer.Deserialize<AuditLogRecord>(File.ReadAllLines(day1File).Single());
                Assert.NotNull(day1Record);
                Assert.Equal(AuditEvents.ContentMutated.Id, day1Record!.EventId);
                Assert.Equal("PostCreated", day1Record.Action);
                Assert.Equal("user-1", day1Record.UserId);
                Assert.Equal("198.51.100.77", day1Record.RemoteIp);
                Assert.Equal(51234, day1Record.RemotePort);
                Assert.Equal("trace-abc", day1Record.TraceId);

                var day2Record = JsonSerializer.Deserialize<AuditLogRecord>(File.ReadAllLines(day2File).Single());
                Assert.NotNull(day2Record);
                Assert.Equal(AuditEvents.ModerationAction.Id, day2Record!.EventId);
                Assert.Equal("Warning", day2Record.Level);
                Assert.Equal("UserSuspended", day2Record.Action);
            } finally {
                if (Directory.Exists(tempDir)) {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void AuditLogger_ThrottlesRateLimitFloodsPerPolicyAndIp_AndReportsSuppressedCount() {
            var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 4, 20, 12, 0, 0, TimeSpan.Zero));
            var logProvider = new RecordingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logProvider));
            using var auditLogger = new AuditLogger(
                loggerFactory,
                Options.Create(new AuditLogConf { Enabled = true, RateLimitLogWindowSeconds = 60 }),
                timeProvider);

            var attackerContext = new DefaultHttpContext();
            attackerContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
            attackerContext.Connection.RemotePort = 40001;
            attackerContext.Request.Path = "/Account/Login";

            for (var i = 0; i < 5; i++) {
                auditLogger.LogRateLimitRejected(attackerContext, "RateLimitRejected", PasswordLoginRateLimitConf.PolicyName);
            }

            // 同一ウィンドウ内の5連打は初回1件のみ出力される
            Assert.Single(logProvider.Entries);

            // 別IPからの拒否はスロットルに巻き込まれず即座に出力される
            var otherIpContext = new DefaultHttpContext();
            otherIpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.99");
            auditLogger.LogRateLimitRejected(otherIpContext, "RateLimitRejected", PasswordLoginRateLimitConf.PolicyName);
            Assert.Equal(2, logProvider.Entries.Count);

            // ウィンドウ経過後の次回発火時に、前ウィンドウで抑制された件数（4件）が集約記録される
            timeProvider.Advance(TimeSpan.FromSeconds(61));
            auditLogger.LogRateLimitRejected(attackerContext, "RateLimitRejected", PasswordLoginRateLimitConf.PolicyName);

            Assert.Equal(3, logProvider.Entries.Count);
            Assert.Contains("SuppressedInPrevWindow=4", logProvider.Entries[2].Message);
        }

        [Fact]
        public async Task AccountController_Login_AuditsFailuresAndSuccess_WithoutLoggingTypedUserNameOrPassword() {
            using var sp = BuildIdentityServiceProvider(out var db);
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser {
                Id = "login-user-1",
                UserName = "ValidMember",
                Email = "member@example.com",
                EmailConfirmed = true,
                DateOfBirth = new DateOnly(1995, 5, 5)
            };
            Assert.True((await userManager.CreateAsync(user, "CorrectHorseBattery1!")).Succeeded);

            var httpContext = new DefaultHttpContext { TraceIdentifier = "login-trace-1" };
            httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.88");
            httpContext.Connection.RemotePort = 52345;
            httpContext.Request.Path = "/Account/Login";

            var signInManager = new ConfigurableSignInManager(userManager, httpContext);
            var auditLogger = new RecordingAuditLogger();
            var actionContext = new ActionContext(httpContext, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var controller = new AccountController(
                userManager,
                signInManager,
                new NoOpEmailSender(),
                NullLogger<AccountController>.Instance,
                db,
                new PassThroughLocalizer(),
                new AllowTurnstileService(),
                moderationRoleService: null,
                auditLogger: auditLogger) {
                ControllerContext = new ControllerContext(actionContext),
                Url = new LocalCheckUrlHelper(actionContext)
            };

            // 誤ってユーザー名欄にパスワードを入力したケースを想定：入力文字列が監査ログに一切残らないことを検証
            const string accidentalSecretInUserName = "MyMistakenPassword!98765";
            await controller.Login(new LoginViewModel {
                UserName = accidentalSecretInUserName,
                Password = "WrongPassword123!"
            }, "turnstile-ok");

            var failedRecord = Assert.Single(auditLogger.Entries);
            Assert.Equal(AuditEvents.LoginFailed, failedRecord.EventId);
            Assert.Null(failedRecord.UserId);
            Assert.Equal("Reason=UserNotFound", failedRecord.Detail);
            Assert.DoesNotContain(accidentalSecretInUserName, failedRecord.Detail ?? string.Empty);

            auditLogger.Entries.Clear();
            controller.ModelState.Clear();

            signInManager.NextResult = Microsoft.AspNetCore.Identity.SignInResult.Failed;
            await controller.Login(new LoginViewModel {
                UserName = "ValidMember",
                Password = "WrongPassword123!"
            }, "turnstile-ok");

            var wrongPassRecord = Assert.Single(auditLogger.Entries);
            Assert.Equal(AuditEvents.LoginFailed, wrongPassRecord.EventId);
            Assert.Equal("login-user-1", wrongPassRecord.UserId);
            Assert.Equal("Reason=InvalidPassword", wrongPassRecord.Detail);

            auditLogger.Entries.Clear();
            controller.ModelState.Clear();

            signInManager.NextResult = Microsoft.AspNetCore.Identity.SignInResult.Success;
            var okResult = await controller.Login(new LoginViewModel {
                UserName = "ValidMember",
                Password = "CorrectHorseBattery1!"
            }, "turnstile-ok");

            Assert.IsType<RedirectToActionResult>(okResult);
            var successRecord = Assert.Single(auditLogger.Entries);
            Assert.Equal(AuditEvents.LoginSucceeded, successRecord.EventId);
            Assert.Equal("PasswordLogin", successRecord.Action);
            Assert.Equal("login-user-1", successRecord.UserId);
        }

        [Fact]
        public async Task ReportModerationAndAdminDelete_EmitAuditEvents_WithoutLeakingFreeformDetails() {
            using var sp = BuildIdentityServiceProvider(out var db);
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();

            var admin = new ApplicationUser { Id = "admin-1", UserName = "AdminOp", DateOfBirth = new DateOnly(1990, 1, 1) };
            var author = new ApplicationUser { Id = "author-1", UserName = "PostAuthor", IsProfilePublic = true, DateOfBirth = new DateOnly(1995, 1, 1) };
            var reporter = new ApplicationUser { Id = "reporter-1", UserName = "ReporterUser", DateOfBirth = new DateOnly(1996, 1, 1) };
            Assert.True((await userManager.CreateAsync(admin, "ValidPass123!")).Succeeded);
            Assert.True((await userManager.CreateAsync(author, "ValidPass123!")).Succeeded);
            Assert.True((await userManager.CreateAsync(reporter, "ValidPass123!")).Succeeded);

            db.Posts.Add(new Post {
                Id = 500,
                UserId = "author-1",
                FandomId = 1,
                Subject = "Sensitive Post Subject",
                Body = "Sensitive Post Body",
                IsPublic = true
            });
            await db.SaveChangesAsync();

            var auditLogger = new RecordingAuditLogger();

            // 1. 通報作成：自由記述欄（Details）や投稿本文が監査ログに出力されないこと
            var reportHttp = CreateAuthenticatedHttpContext("reporter-1");
            var reportActionCtx = new ActionContext(reportHttp, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var reportController = new ReportController(db, new PassThroughLocalizer(), auditLogger) {
                ControllerContext = new ControllerContext(reportActionCtx),
                Url = new LocalCheckUrlHelper(reportActionCtx),
                TempData = new TempDataDictionary(reportHttp, new StubTempDataProvider())
            };

            const string freeformReportText = "Private victim contact info do-not-log@example.com";
            await reportController.Create(new ReportCreateViewModel {
                TargetType = ModerationTargetType.Post,
                TargetId = "500",
                Reason = ModerationReportReason.Harassment,
                Details = freeformReportText,
                ReturnUrl = "/Post/Details/500"
            });

            var reportAudit = Assert.Single(auditLogger.Entries);
            Assert.Equal(AuditEvents.ModerationAction, reportAudit.EventId);
            Assert.Equal("ReportSubmitted", reportAudit.Action);
            Assert.Equal("reporter-1", reportAudit.UserId);
            Assert.Equal("500", reportAudit.TargetId);
            Assert.DoesNotContain("do-not-log@example.com", reportAudit.Detail ?? string.Empty);

            auditLogger.Entries.Clear();

            // 2. 管理者による他者投稿の削除：ModerationAction (AdminPostDeleted, Warning) として記録されること
            var adminHttp = CreateAuthenticatedHttpContext("admin-1", isAdmin: true);
            var adminActionCtx = new ActionContext(adminHttp, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());
            var postController = new PostController(
                db,
                null!,
                null!,
                null!,
                new MarkdownService(),
                new PassThroughLocalizer(),
                auditLogger: auditLogger) {
                ControllerContext = new ControllerContext(adminActionCtx),
                Url = new LocalCheckUrlHelper(adminActionCtx),
                TempData = new TempDataDictionary(adminHttp, new StubTempDataProvider())
            };

            await postController.Delete(500);

            var adminDeleteAudit = Assert.Single(auditLogger.Entries);
            Assert.Equal(AuditEvents.ModerationAction, adminDeleteAudit.EventId);
            Assert.Equal(LogLevel.Warning, adminDeleteAudit.Level);
            Assert.Equal("AdminPostDeleted", adminDeleteAudit.Action);
            Assert.Equal("admin-1", adminDeleteAudit.UserId);
            Assert.Contains("OwnerUserId=author-1", adminDeleteAudit.Detail);

            auditLogger.Entries.Clear();

            // 3. 管理者によるアカウント凍結
            var moderationController = new ModerationController(db, userManager, new PassThroughLocalizer(), auditLogger: auditLogger) {
                ControllerContext = new ControllerContext(adminActionCtx),
                Url = new LocalCheckUrlHelper(adminActionCtx),
                TempData = new TempDataDictionary(adminHttp, new StubTempDataProvider())
            };

            await moderationController.SuspendUser("author-1", "/Moderation");

            var suspendAudit = Assert.Single(auditLogger.Entries);
            Assert.Equal(AuditEvents.ModerationAction, suspendAudit.EventId);
            Assert.Equal(LogLevel.Warning, suspendAudit.Level);
            Assert.Equal("UserSuspended", suspendAudit.Action);
            Assert.Equal("admin-1", suspendAudit.UserId);
            Assert.Equal("author-1", suspendAudit.TargetId);
        }

        private static DefaultHttpContext CreateAuthenticatedHttpContext(string userId, bool isAdmin = false) {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            if (isAdmin) {
                claims.Add(new Claim(ClaimTypes.Role, ModerationConf.AdminRoleName));
            }
            var ctx = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
            };
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
            ctx.Connection.RemotePort = 55000;
            return ctx;
        }

        private static ServiceProvider BuildIdentityServiceProvider(out ApplicationDbContext db) {
            var services = new ServiceCollection();
            var dbName = Guid.NewGuid().ToString();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(opt => opt.UseInMemoryDatabase(dbName));
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            var sp = services.BuildServiceProvider();
            db = sp.GetRequiredService<ApplicationDbContext>();
            db.Fandoms.Add(new Fandom { Id = 1, Name = "創作" });
            db.SaveChanges();
            return sp;
        }

        private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider {
            private DateTimeOffset _utcNow = initialUtc;
            public override DateTimeOffset GetUtcNow() => _utcNow;
            public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
        }

        private sealed class StubEmailSender(
            IOptions<SMTPServerConf> options,
            ILogger<EmailSender> logger,
            IStringLocalizer<SharedResource> localizer,
            bool shouldThrow) : EmailSender(options, logger, localizer) {
            protected override Task SendMimeMessageAsync(MimeMessage mimeMessage) {
                if (shouldThrow) {
                    throw new InvalidOperationException("Simulated SMTP failure");
                }
                return Task.CompletedTask;
            }
        }

        private sealed record CapturedLogEntry(LogLevel Level, EventId EventId, string Category, string Message, Exception? Exception);

        private sealed class RecordingLoggerProvider : ILoggerProvider {
            public List<CapturedLogEntry> Entries { get; } = [];
            public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, Entries);
            public void Dispose() { }

            private sealed class RecordingLogger(string category, List<CapturedLogEntry> entries) : ILogger {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
                    entries.Add(new CapturedLogEntry(logLevel, eventId, category, formatter(state, exception), exception));
                }
            }
        }

        private sealed record CapturedAuditEntry(
            EventId EventId,
            LogLevel Level,
            string Action,
            string? UserId,
            string? TargetType,
            string? TargetId,
            string? Detail);

        private sealed class RecordingAuditLogger : IAuditLogger {
            public List<CapturedAuditEntry> Entries { get; } = [];

            public void Log(
                EventId eventId,
                LogLevel level,
                string action,
                HttpContext? httpContext,
                string? userId = null,
                string? targetType = null,
                string? targetId = null,
                string? detail = null) {
                Entries.Add(new CapturedAuditEntry(eventId, level, action, userId, targetType, targetId, detail));
            }

            public void LogRateLimitRejected(HttpContext? httpContext, string action, string policy, string? detail = null) {
                Entries.Add(new CapturedAuditEntry(AuditEvents.RateLimitRejected, LogLevel.Warning, action, null, null, null, $"Policy={policy};{detail}"));
            }
        }

        private sealed class ConfigurableSignInManager(UserManager<ApplicationUser> userManager, HttpContext httpContext)
            : SignInManager<ApplicationUser>(userManager, new HttpContextAccessor { HttpContext = httpContext }, new StubClaimsFactory(), null!, NullLogger<SignInManager<ApplicationUser>>.Instance, null!, null!) {
            public Microsoft.AspNetCore.Identity.SignInResult NextResult { get; set; } = Microsoft.AspNetCore.Identity.SignInResult.Failed;
            public override Task<Microsoft.AspNetCore.Identity.SignInResult> PasswordSignInAsync(ApplicationUser user, string password, bool isPersistent, bool lockoutOnFailure) =>
                Task.FromResult(NextResult);
        }

        private sealed class StubClaimsFactory : IUserClaimsPrincipalFactory<ApplicationUser> {
            public Task<ClaimsPrincipal> CreateAsync(ApplicationUser user) => Task.FromResult(new ClaimsPrincipal());
        }

        private sealed class AllowTurnstileService : ITurnstileService {
            public Task<bool> VerifyAsync(string? token, string expectedAction, string? remoteIp = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        }

        private sealed class NoOpEmailSender : IAppEmailSender {
            public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) => Task.CompletedTask;
            public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) => Task.CompletedTask;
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
