using Meguri;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Http;

// ビルダーを作成
var builder = WebApplication.CreateBuilder(args);

if (!builder.Environment.IsDevelopment()) {
    builder.Logging.AddJsonConsole(options => {
        options.IncludeScopes = true;
        options.UseUtcTimestamp = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        options.JsonWriterOptions = new System.Text.Json.JsonWriterOptions {
            Indented = false
        };
    });
}

// appsettings.jsonや環境変数のURLを最優先として
// KestralのデフォルトのURL（http://localhost:5000）が使われないようにする
builder.WebHost.UseSetting(WebHostDefaults.PreferHostingUrlsKey, "true");

// DB接続文字列をappsettings.jsonから取得
var connectionString = builder.Configuration.GetConnectionString(
    "DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found."
);
// DBコンテキストをサービスに登録（PostgreSQL使用）
builder.Services.AddDbContext<ApplicationDbContext>(
    options => options.UseNpgsql(connectionString)
);
// データベースエラー詳細表示機能を登録
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

// ASP.NET Core Identityを設定（ユーザー認証・認可システム）
var identitySection = builder.Configuration.GetSection("Identity");
if (!identitySection.Exists()) {
    throw new InvalidOperationException("Configuration section 'Identity' not found in appsettings.json.");
}
if (identitySection.GetValue<int?>("Password:RequiredLength") is null or <= 0) {
    throw new InvalidOperationException("Configuration value 'Identity:Password:RequiredLength' must be a positive integer.");
}
if (identitySection.GetValue<int?>("Password:MaxLength") is null or <= 0) {
    throw new InvalidOperationException("Configuration value 'Identity:Password:MaxLength' must be a positive integer.");
}

builder.Services
    .AddIdentity<ApplicationUser, IdentityRole>(options => {
        options.SignIn.RequireConfirmedEmail = true;
        options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;   // Passkeyテーブルを使用

        // パスワード強度・アカウントロックアウト設定を appsettings.json の Identity セクションから読み込み
        identitySection.Bind(options);
    })
    .AddErrorDescriber<LocalizedIdentityErrorDescriber>()
    .AddPasswordValidator<Meguri.Validation.CommonPasswordValidator>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();                    // パスワードリセット、2要素認証用のトークン生成機能

// DataProtection鍵の永続化設定（再起動・再デプロイ時の認証Cookie・CSRFトークン失効防止）
var dataProtectionBuilder = builder.Services.AddDataProtection()
    .SetApplicationName("meguri");
var dataProtectionKeysDir = builder.Configuration["DataProtection:KeysDirectory"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysDir)) {
    var keysDirInfo = new System.IO.DirectoryInfo(dataProtectionKeysDir);
    keysDirInfo.Create();
    dataProtectionBuilder.PersistKeysToFileSystem(keysDirInfo);
}

var cookieSecurePolicy = builder.Environment.IsDevelopment()
    ? CookieSecurePolicy.SameAsRequest
    : CookieSecurePolicy.Always;

// 認証Cookieのセキュリティ設定
builder.Services.ConfigureApplicationCookie(options => {
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = cookieSecurePolicy;
    options.SlidingExpiration = true;
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
});

builder.Services.AddAntiforgery(options => {
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = cookieSecurePolicy;
});

// 存在しないユーザーの認証Cookie対策（DB全削除初期化時のみ毎リクエスト検証、通常時は30分間隔でパフォーマンス確保）
var validateStampEveryRequest = builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue<bool>("DatabaseInitialization:DeleteAllData");
builder.Services.Configure<SecurityStampValidatorOptions>(options => {
    options.ValidationInterval = validateStampEveryRequest ? TimeSpan.Zero : TimeSpan.FromMinutes(30);
    options.OnRefreshingPrincipal = context => {
        if (context.CurrentPrincipal != null && context.NewPrincipal?.Identity is System.Security.Claims.ClaimsIdentity newIdentity) {
            foreach (var claim in context.CurrentPrincipal.Claims) {
                if ((claim.Type == System.Security.Claims.ClaimTypes.AuthenticationMethod || claim.Type == "amr")
                    && !newIdentity.HasClaim(claim.Type, claim.Value)) {
                    newIdentity.AddClaim(new System.Security.Claims.Claim(claim.Type, claim.Value));
                }
            }
        }
        return Task.CompletedTask;
    };
});

// メール送信サービスの設定と登録
var smtpServerConf = builder.Configuration.GetSection("SMTPServerConf");                                    // appsettings.jsonからSMTPサーバー設定を取得
builder.Services.AddTransient<IAppEmailSender, EmailSender>();                                              // アプリケーション拡張メール送信サービスをDIコンテナに登録
builder.Services.AddTransient<Microsoft.AspNetCore.Identity.IEmailSender<ApplicationUser>, EmailSender>();  // Identity用メール送信サービスをDIコンテナに登録(使用時に毎回新しいインスタンスを生成)
builder.Services.Configure<SMTPServerConf>(smtpServerConf);                                                 // SMTPサーバー設定をオプションパターンで利用可能にする

// タグ・シソーラスサービス
builder.Services.AddScoped<ITagService, TagService>();

// 通知サービス
builder.Services.AddScoped<INotificationService, NotificationService>();

// モデレーション・Adminロール自動付与サービス
builder.Services.Configure<ModerationConf>(builder.Configuration.GetSection("Moderation"));
builder.Services.AddScoped<IModerationRoleService, ModerationRoleService>();

// セキュリティ・発信者情報監査ログ設定とサービス
builder.Services.Configure<AuditLogConf>(builder.Configuration.GetSection("AuditLogging"));
builder.Services.AddSingleton<IAuditLogger, AuditLogger>();

// Cloudflare R2 ストレージ設定とサービス
var r2StorageConf = builder.Configuration.GetSection("R2Storage");
builder.Services.Configure<R2StorageConf>(r2StorageConf);
builder.Services.AddScoped<IR2StorageService, R2StorageService>();

// ユーザーバックアップ設定・アーカイブ生成・バックグラウンドワーカー
builder.Services.Configure<BackupConf>(builder.Configuration.GetSection("Backup"));
builder.Services.AddScoped<IBackupArchiveBuilder, BackupArchiveBuilder>();
builder.Services.AddHostedService<BackupWorkerService>();

// 画像検証・変換・圧縮サービス
builder.Services.AddScoped<IImageProcessingService, ImageProcessingService>();

// GitHub互換Markdown変換・サニタイズサービス
builder.Services.AddSingleton<IMarkdownService, MarkdownService>();

// 全体の標準リクエスト上限は10MBに抑え、複数画像添付アクションのみ個別に200MBを許可する
const long defaultMaxRequestSizeBytes = 10L * 1024 * 1024; // 10MB
builder.WebHost.ConfigureKestrel(options => {
    options.Limits.MaxRequestBodySize = defaultMaxRequestSizeBytes;
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options => {
    options.MultipartBodyLengthLimit = defaultMaxRequestSizeBytes;
});

// Cloudflare Turnstile 設定とサービス
var turnstileConf = builder.Configuration.GetSection("Turnstile");
builder.Services.Configure<TurnstileConf>(turnstileConf);
builder.Services.AddHttpClient<ITurnstileService, TurnstileService>();


// MVC機能を有効化(コントローラーとビューのサポートを追加)
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
var sharedResManager = new System.Resources.ResourceManager("Meguri.Resources.SharedResource", typeof(SharedResource).Assembly);
builder.Services
    .AddControllersWithViews(options => {
        var p = options.ModelBindingMessageProvider;
        p.SetValueIsInvalidAccessor(x => string.Format(sharedResManager.GetString("Validation_ValueIsInvalid", CultureInfo.CurrentUICulture) ?? "'{0}' is invalid.", x));
        p.SetValueMustBeANumberAccessor(x => string.Format(sharedResManager.GetString("Validation_ValueMustBeANumber", CultureInfo.CurrentUICulture) ?? "The field {0} must be a number.", x));
        p.SetMissingBindRequiredValueAccessor(x => string.Format(sharedResManager.GetString("Validation_MissingBindRequiredValue", CultureInfo.CurrentUICulture) ?? "A value for the '{0}' parameter or property was not provided.", x));
        p.SetAttemptedValueIsInvalidAccessor((x, y) => string.Format(sharedResManager.GetString("Validation_AttemptedValueIsInvalid", CultureInfo.CurrentUICulture) ?? "The value '{0}' is not valid for {1}.", x, y));
        p.SetMissingKeyOrValueAccessor(() => sharedResManager.GetString("Validation_MissingKeyOrValue", CultureInfo.CurrentUICulture) ?? "A value is required.");
        p.SetUnknownValueIsInvalidAccessor(x => string.Format(sharedResManager.GetString("Validation_UnknownValueIsInvalid", CultureInfo.CurrentUICulture) ?? "The supplied value is invalid for {0}.", x));
        p.SetValueMustNotBeNullAccessor(x => sharedResManager.GetString("Validation_ValueMustNotBeNull", CultureInfo.CurrentUICulture) ?? "The value is invalid.");
        p.SetNonPropertyAttemptedValueIsInvalidAccessor(x => string.Format(sharedResManager.GetString("Validation_ValueIsInvalid", CultureInfo.CurrentUICulture) ?? "'{0}' is invalid.", x));
        p.SetNonPropertyUnknownValueIsInvalidAccessor(() => sharedResManager.GetString("Validation_ValueMustNotBeNull", CultureInfo.CurrentUICulture) ?? "The value is invalid.");
        p.SetNonPropertyValueMustBeANumberAccessor(() => string.Format(sharedResManager.GetString("Validation_ValueMustBeANumber", CultureInfo.CurrentUICulture) ?? "The field {0} must be a number.", ""));
    })
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(options => {
        options.DataAnnotationLocalizerProvider = (type, factory) => factory.Create(typeof(SharedResource));
    });



// Apacheなどのリバースプロキシ対応設定
// リバースプロキシ経由でアクセスされた際に、クライアントの実際のIPアドレスやプロトコル(HTTP/HTTPS)を
// 正しく取得できるようにする設定
var configuredKnownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>();
var trustedProxies = ClientConnectionMetadata.ParseTrustedProxies(configuredKnownProxies);

builder.Services.Configure<ForwardedHeadersOptions>(options => {
    // X-Forwarded-For: クライアントの実IPアドレスを取得
    // X-Forwarded-Proto: クライアントが使用したプロトコル(http/https)を取得
    // これらのヘッダーをASP.NET Coreが信頼して処理するように設定
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    // デフォルトで信頼されているプライベートネットワークとプロキシをすべてクリア
    // これにより、明示的に指定したプロキシのみを信頼する設定にする
    // （セキュリティ上、すべてのプロキシを信頼しない場合はこの行を削除）
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();

    foreach (var proxyIp in trustedProxies) {
        options.KnownProxies.Add(proxyIp);
    }
});

// IPアドレス制限(全体アクセス制限 + パスワードログイン・パスキー試行レート制限)
var ipRateLimitConf = builder.Configuration.GetSection("IpRateLimiting").Get<IpRateLimitConf>() ?? new IpRateLimitConf();
var passwordLoginRateLimitConf = builder.Configuration.GetSection("PasswordLoginRateLimiting").Get<PasswordLoginRateLimitConf>() ?? new PasswordLoginRateLimitConf();
var passkeyRateLimitConf = builder.Configuration.GetSection("PasskeyRateLimiting").Get<PasskeyRateLimitConf>() ?? new PasskeyRateLimitConf();
var writeRateLimitConf = builder.Configuration.GetSection("WriteRateLimiting").Get<WriteRateLimitConf>() ?? new WriteRateLimitConf();
var ipBlockList = new IpBlockList();
var blockDuration = TimeSpan.FromMinutes(Math.Max(1, ipRateLimitConf.BlockMinutes));
const string endpointRateLimitMarkerKey = "EndpointRateLimitPolicy";

builder.Services.AddRateLimiter(options => {
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    if (ipRateLimitConf.Enabled) {
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext => {
            var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions {
                // MaxRequests回目のアクセスで制限に達するため、許可数は MaxRequests - 1
                PermitLimit = Math.Max(1, ipRateLimitConf.MaxRequests - 1),
                Window = TimeSpan.FromMinutes(Math.Max(1, ipRateLimitConf.WindowMinutes)),
                QueueLimit = 0
            });
        });
    }

    options.AddPolicy(PasswordLoginRateLimitConf.PolicyName, httpContext => {
        if (!passwordLoginRateLimitConf.Enabled) {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }
        httpContext.Items[endpointRateLimitMarkerKey] = PasswordLoginRateLimitConf.PolicyName;
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions {
            PermitLimit = Math.Max(1, passwordLoginRateLimitConf.MaxAttempts),
            Window = TimeSpan.FromMinutes(Math.Max(1, passwordLoginRateLimitConf.WindowMinutes)),
            QueueLimit = 0
        });
    });

    options.AddPolicy(PasskeyRateLimitConf.PolicyName, httpContext => {
        if (!passkeyRateLimitConf.Enabled) {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }
        httpContext.Items[endpointRateLimitMarkerKey] = PasskeyRateLimitConf.PolicyName;
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions {
            PermitLimit = Math.Max(1, passkeyRateLimitConf.MaxAttempts),
            Window = TimeSpan.FromMinutes(Math.Max(1, passkeyRateLimitConf.WindowMinutes)),
            QueueLimit = 0
        });
    });

    options.AddPolicy(WriteRateLimitConf.PolicyName, httpContext => {
        if (!writeRateLimitConf.Enabled) {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }
        httpContext.Items[endpointRateLimitMarkerKey] = WriteRateLimitConf.PolicyName;
        var userKey = httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(userKey, _ => new FixedWindowRateLimiterOptions {
            PermitLimit = Math.Max(1, writeRateLimitConf.MaxAttempts),
            Window = TimeSpan.FromMinutes(Math.Max(1, writeRateLimitConf.WindowMinutes)),
            QueueLimit = 0
        });
    });

    options.OnRejected = (context, _) => {
        var auditLogger = context.HttpContext.RequestServices.GetService<IAuditLogger>();
        var isEndpointPolicy = context.HttpContext.Items.TryGetValue(endpointRateLimitMarkerKey, out var policyObj)
            && policyObj is string endpointPolicyName
            && !string.IsNullOrEmpty(endpointPolicyName);
        if (!isEndpointPolicy && ipRateLimitConf.Enabled) {
            var ip = context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            ipBlockList.Block(ip, blockDuration);
            string? blockedDetail = null;
            if (ipBlockList.TryGetBlockedUntil(ip, out var until)) {
                var retryAfter = (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds);
                context.HttpContext.Response.Headers.RetryAfter = Math.Max(retryAfter, 1).ToString();
                blockedDetail = $"BlockedUntilUtc={until.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}";
            }
            auditLogger?.LogRateLimitRejected(context.HttpContext, "GlobalIpBlocked", "GlobalIp", blockedDetail);
        } else {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterSpan)) {
                var retryAfter = (int)Math.Ceiling(retryAfterSpan.TotalSeconds);
                context.HttpContext.Response.Headers.RetryAfter = Math.Max(retryAfter, 1).ToString();
            }
            var policyName = isEndpointPolicy ? (string)policyObj! : "Unknown";
            auditLogger?.LogRateLimitRejected(context.HttpContext, "RateLimited", policyName);
        }
        return ValueTask.CompletedTask;
    };
});

// アプリケーションのビルド(サービス登録完了後
var app = builder.Build();

var supportedCultures = new[] {
    new CultureInfo("ja"),
    new CultureInfo("en")
};

var localizationOptions = new RequestLocalizationOptions {
    DefaultRequestCulture = new RequestCulture("ja"),
    SupportedCultures = supportedCultures,
    SupportedUICultures = supportedCultures
};

localizationOptions.ApplyCurrentCultureToResponseHeaders = true;

// UseForwardedHeaders() による RemoteIpAddress 書き換え前にプロキシ検証と TraceId / X-Client-Port 取得を行う
app.Use((context, next) => {
    ClientConnectionMetadata.CaptureBeforeForwardedHeaders(context, trustedProxies);
    return next(context);
});

// リバースプロキシのヘッダーを処理（UseRouting()より前に配置）
app.UseForwardedHeaders();

// 開発時のみデータベース開発者ページを有効化する
if (app.Environment.IsDevelopment()) {
    app.UseDeveloperExceptionPage();
    app.UseMigrationsEndPoint();
} else {
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.Use(async (context, next) => {
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});

if (ipRateLimitConf.Enabled) {
    app.Use(async (context, next) => {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (ipBlockList.TryGetBlockedUntil(ip, out var until)) {
            var retryAfter = (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = Math.Max(retryAfter, 1).ToString();
            return;
        }
        await next();
    });
}

app.UseRequestLocalization(localizationOptions);

// 静的ファイル(CSS、JavaScript、画像など)をwwwrootフォルダから配信
app.UseStaticFiles();

// ルーティングを有効化(URLをコントローラー/アクションにマッピング)
app.UseRouting();

// エンドポイント単位のレート制限属性([EnableRateLimiting])を有効にするためUseRoutingの後に配置
if (ipRateLimitConf.Enabled || passwordLoginRateLimitConf.Enabled || passkeyRateLimitConf.Enabled || writeRateLimitConf.Enabled) {
    app.UseRateLimiter();
}

// 認証ミドルウェア(ユーザーが誰かを確認)
app.UseAuthentication();

// 凍結済み・退会済みユーザーの既存セッションを即時遮断
app.Use(async (context, next) => {
    if (context.User.Identity?.IsAuthenticated == true) {
        var userId = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(userId)) {
            var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
            var userState = await db.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.IsSuspended, u.IsWithdrawn })
                .FirstOrDefaultAsync(context.RequestAborted);
            if (userState == null || userState.IsSuspended || userState.IsWithdrawn) {
                var auditLogger = context.RequestServices.GetService<IAuditLogger>();
                var reason = userState == null ? "UserMissing" : userState.IsSuspended ? "UserSuspended" : "UserWithdrawn";
                var logLevel = userState?.IsSuspended == true ? LogLevel.Warning : LogLevel.Information;
                auditLogger?.LogSessionRevoked(context, userId, reason, logLevel);

                var signInManager = context.RequestServices.GetRequiredService<SignInManager<ApplicationUser>>();
                await signInManager.SignOutAsync();
                if (!context.Request.Path.StartsWithSegments("/Account/Lockout")) {
                    context.Response.Redirect("/Account/Lockout");
                    return;
                }
                context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
            }
        }
    }
    await next();
});

// 認可ミドルウェア(ユーザーがアクセス権限を持っているか確認)
app.UseAuthorization();

// MVCルーティングを設定(デフォルト: /Home/Index)
// {controller=Home}: デフォルトコントローラーはHome
// {action=Index}: デフォルトアクションはIndex
// {id?}: idパラメータは省略可能
app.MapGet("/healthz", async (ApplicationDbContext db, ILoggerFactory loggerFactory, System.Threading.CancellationToken ct) => {
    try {
        var canConnect = await db.Database.CanConnectAsync(ct);
        if (!canConnect) {
            loggerFactory.CreateLogger("HealthCheck").LogError("Database connectivity check (/healthz) returned false.");
        }
        return canConnect
            ? Results.Ok(new { status = "Healthy" })
            : Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
        loggerFactory.CreateLogger("HealthCheck").LogError(ex, "Database connectivity check (/healthz) failed with an exception.");
        return Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapControllerRoute(
    name: "profile",
    pattern: "Profile/{id}",
    defaults: new { controller = "Profile", action = "Details" },
    constraints: new { id = new Meguri.Validation.ProfileUserNameRouteConstraint() });

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// 設定に応じて全データ削除（開発環境限定）と初期データ登録（シード）を実行
using (var scope = app.Services.CreateScope()) {
    var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("DatabaseInitialization:DeleteAllData")) {
        await DbInitializer.DeleteAllDataAsync(dbContext);
    }

    await DbInitializer.InitializeAsync(
        dbContext,
        app.Configuration,
        scope.ServiceProvider.GetService<Meguri.Services.IR2StorageService>(),
        app.Environment.ContentRootPath);

    var moderationLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("ModerationInit");
    try {
        var moderationRoleService = scope.ServiceProvider.GetRequiredService<IModerationRoleService>();
        await moderationRoleService.EnsureAdminRolesOnStartupAsync();
    } catch (Exception ex) {
        moderationLogger.LogError(ex, "Failed to synchronize Admin roles on startup.");
    }

    var tagCleanupLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("TagCleanup");
    try {
        var tagService = scope.ServiceProvider.GetRequiredService<Meguri.Services.ITagService>();
        var purgedCount = await tagService.PurgeInvalidPlaceholderTagsAsync();
        if (purgedCount > 0) {
            tagCleanupLogger.LogInformation("Purged {PurgedCount} invalid placeholder tag(s) on startup.", purgedCount);
        }
    } catch (Exception ex) {
        tagCleanupLogger.LogError(ex, "Failed to purge invalid placeholder tags on startup.");
    }

    if (app.Configuration.GetValue<bool>("Sitemap:GenerateOnStartup")) {
        var sitemapLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("SitemapGenerator");
        try {
            var webRootPath = app.Environment.WebRootPath ?? System.IO.Path.Combine(app.Environment.ContentRootPath, "wwwroot");
            var sitemapPath = System.IO.Path.Combine(webRootPath, "sitemap.xml");
            var urlCount = await SitemapGenerator.GenerateAsync(dbContext, sitemapPath, app.Configuration["Site:BaseUrl"]);
            sitemapLogger.LogInformation("Generated {SitemapPath} ({UrlCount} URLs).", sitemapPath, urlCount);
        } catch (Exception ex) {
            sitemapLogger.LogError(ex, "Failed to generate sitemap.xml on startup.");
        }
    }
}

// アプリケーションを起動し、HTTPリクエストの待ち受けを開始
app.Run();

