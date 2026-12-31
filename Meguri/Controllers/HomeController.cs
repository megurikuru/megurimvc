using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.Validation;
using Meguri.ViewModels.Home;
using Meguri.ViewModels.Shared;

namespace Meguri.Controllers {
    // ホーム画面および共通的な機能（言語設定、アバウト、問い合わせ等）を提供するコントローラー
    public class HomeController : Controller {
        private readonly IStringLocalizer<SharedResource> _sharedLocalizer;
        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;

        // HomeController のコンストラクター（依存性の注入）
        public HomeController(
            IStringLocalizer<SharedResource> sharedLocalizer,
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager) {
            _sharedLocalizer = sharedLocalizer;
            _context = context;
            _userManager = userManager;
        }

        // トップページ（インデックス画面）の表示処理
        public async Task<IActionResult> 
            Index(string? search, int? skip) {
            const int pageSize = 10;

            // パラメータの正規化
            var resolvedSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;

            // ユーザーの認証状態とコンテンツ表示設定のチェック
            var isAuthenticated = User.Identity?.IsAuthenticated == true;
            var currentUser = isAuthenticated ? await _userManager.GetUserAsync(User) : null;
            var isAdult = currentUser?.IsAdult() == true;
            var showSexual = isAdult && currentUser!.ShowSexual;
            var showViolence = isAdult && currentUser!.ShowViolence;

            // 1. ベースとなるクエリ（検索キーワードがある場合のみ関連テーブルをJOIN）
            IQueryable<Post> postQuery;
            if (!string.IsNullOrWhiteSpace(search)) {
                var trimmedSearch = search.Trim();
                if (_context.Database.IsRelational()) {
                    var sql = @"
                    SELECT DISTINCT p.*
                    FROM ""Posts"" p
                    LEFT JOIN ""PostTags"" pt ON p.""Id"" = pt.""PostId""
                    LEFT JOIN ""TagConcepts"" tc ON pt.""TagConceptId"" = tc.""Id""
                    LEFT JOIN ""Tags"" t ON tc.""Id"" = t.""TagConceptId""
                    LEFT JOIN ""PostImages"" pi ON p.""Id"" = pi.""PostId""
                    LEFT JOIN ""Images"" i ON pi.""ImageId"" = i.""Id""
                    LEFT JOIN ""ImageTags"" it ON i.""Id"" = it.""ImageId""
                    LEFT JOIN ""TagConcepts"" itc ON it.""TagConceptId"" = itc.""Id""
                    LEFT JOIN ""Tags"" itg ON itc.""Id"" = itg.""TagConceptId""
                    WHERE (
                        p.""Subject"" LIKE @search ESCAPE '\' OR
                        p.""Body"" LIKE @search ESCAPE '\' OR
                        t.""TagText"" LIKE @search ESCAPE '\' OR
                        i.""Name"" LIKE @search ESCAPE '\' OR
                        i.""Alt"" LIKE @search ESCAPE '\' OR
                        i.""Figcaption"" LIKE @search ESCAPE '\' OR
                        itg.""TagText"" LIKE @search ESCAPE '\'
                    )";

                    var escapedPattern = SearchQueryHelper.ToContainsPattern(trimmedSearch);
                    postQuery = _context.Posts.FromSqlRaw(sql, new Npgsql.NpgsqlParameter("@search", escapedPattern));
                } else {
                    postQuery = _context.Posts.Where(p =>
                        p.Subject.Contains(trimmedSearch) ||
                        p.Body.Contains(trimmedSearch) ||
                        p.PostTags.Any(pt => pt.TagConcept != null && pt.TagConcept.Tags.Any(t => t.TagText.Contains(trimmedSearch))) ||
                        p.PostImages.Any(pi => pi.Image != null && (
                            pi.Image.Name.Contains(trimmedSearch) ||
                            pi.Image.Alt.Contains(trimmedSearch) ||
                            pi.Image.Figcaption.Contains(trimmedSearch) ||
                            pi.Image.ImageTags.Any(it => it.TagConcept != null && it.TagConcept.Tags.Any(t => t.TagText.Contains(trimmedSearch))))));
                }
            } else {
                postQuery = _context.Posts;
            }

            postQuery = postQuery.AsNoTracking();

            // 未ログイン時は外部公開かつ性的・暴力表現なしの投稿のみ、ログイン時は外部公開または参加界隈の投稿かつ表示設定に一致する投稿のみ
            if (isAuthenticated && currentUser != null) {
                var currentUserId = currentUser.Id;
                postQuery = postQuery.Where(p =>
                    (p.IsPublic || _context.FandomUsers.Any(fu => fu.UserId == currentUserId && fu.FandomId == p.FandomId)) &&
                    (!p.IsSexual || showSexual) &&
                    (!p.IsViolence || showViolence));
            } else {
                postQuery = postQuery.Where(p => p.IsPublic && !p.IsSexual && !p.IsViolence);
            }

            // 2. 総件数取得とページネーションの調整
            var totalCount = await postQuery.CountAsync();
            if (totalCount > 0 && resolvedSkip >= totalCount) {
                resolvedSkip = Math.Max(0, ((totalCount - 1) / pageSize) * pageSize);
            }

            // 3. 関連データのインクルードとデータ取得（ホーム画面で表示する関連のみ取得）
            var posts = await postQuery
                .AsSplitQuery()
                .Include(p => p.User)
                .Include(p => p.Fandom).ThenInclude(f => f.Translations)
                .Include(p => p.PostImages)
                    .ThenInclude(pi => pi.Image)
                .OrderByDescending(p => p.CreatedAt)
                .Skip(resolvedSkip)
                .Take(pageSize)
                .ToListAsync();

            var topFandoms = await _context.Fandoms
                .AsNoTracking()
                .AsSplitQuery()
                .Include(f => f.Translations)
                .Include(f => f.ChildFandoms.OrderBy(c => c.Id)).ThenInclude(c => c.Translations)
                .Where(f => f.ParentFandomId == null)
                .OrderBy(f => f.Id)
                .ToListAsync();
            var fandoms = await _context.Fandoms
                .AsNoTracking()
                .Include(f => f.Translations)
                .OrderBy(f => f.Id)
                .ToListAsync();

            // ユーザー名検索（部分一致）。マイページの閲覧条件に合わせ、未ログイン時は公開マイページのみ
            var users = new List<ApplicationUser>();
            if (!string.IsNullOrWhiteSpace(search)) {
                var keyword = search.Trim();
                var baseUsersQuery = _context.Users
                    .AsNoTracking()
                    .Where(u => (isAuthenticated || u.IsProfilePublic) && !u.IsWithdrawn && u.UserName != null);

                if (_context.Database.IsRelational()) {
                    var pattern = SearchQueryHelper.ToContainsPattern(keyword);
                    baseUsersQuery = baseUsersQuery.Where(u => EF.Functions.ILike(u.UserName!, pattern, SearchQueryHelper.EscapeCharacter));
                } else {
                    baseUsersQuery = baseUsersQuery.Where(u => u.UserName!.Contains(keyword, StringComparison.OrdinalIgnoreCase));
                }

                users = await baseUsersQuery
                    .OrderBy(u => u.UserName)
                    .Take(20)
                    .ToListAsync();
            }

            var viewModel = new HomeIndexViewModel {
                Search = search,
                Posts = posts,
                Users = users,
                TopFandoms = topFandoms,
                Fandoms = fandoms,
                PostsPageSize = pageSize,
                PostsTotalCount = totalCount,
                PostsSkip = resolvedSkip,
                PostsHasPrevious = resolvedSkip > 0,
                PostsHasNext = resolvedSkip + posts.Count < totalCount,
                PostsPreviousSkip = Math.Max(0, resolvedSkip - pageSize),
                PostsNextSkip = resolvedSkip + pageSize
            };

            return View(viewModel);
        }

        // 言語・カルチャ切り替え処理（クッキーに選択された言語情報を保存）
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetLanguage(string culture, string returnUrl) {
            if (string.Equals(culture, "ja", StringComparison.OrdinalIgnoreCase)
                || string.Equals(culture, "en", StringComparison.OrdinalIgnoreCase)) {
                var normalizedCulture = culture.ToLowerInvariant();
                // クッキーに言語設定を保存（有効期限: 1年）
                Response.Cookies.Append(
                    CookieRequestCultureProvider.DefaultCookieName,
                    CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(normalizedCulture)),
                    new CookieOptions {
                        Expires = DateTimeOffset.UtcNow.AddYears(1),
                        IsEssential = true,
                        HttpOnly = true,
                        Secure = Request.IsHttps,
                        SameSite = SameSiteMode.Lax
                    }
                );
            }

            // ローカルURLであれば元のページへリダイレクト、それ以外はトップページへ
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            return RedirectToAction(nameof(Index));
        }

        // プライバシーポリシー画面の表示
        public IActionResult Privacy() {
            return View();
        }

        // 利用規約画面の表示
        public IActionResult Terms() {
            return View();
        }

        // 運営者情報画面の表示
        public IActionResult Operator() {
            return View();
        }

        // エラー画面の表示
        public IActionResult Error() {
            var requestId = ClientConnectionMetadata.ResolveTraceId(HttpContext)
                ?? Activity.Current?.Id
                ?? HttpContext?.TraceIdentifier;
            return View(new ErrorViewModel { RequestId = requestId });
        }
    }
}