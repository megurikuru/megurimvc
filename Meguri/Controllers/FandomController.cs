using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Fandom;
using Meguri.ViewModels.Shared;

namespace Meguri.Controllers {
    public class FandomController : Controller {
        private readonly ApplicationDbContext _context;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly IAuditLogger _auditLogger;

        public FandomController(
            ApplicationDbContext context,
            IStringLocalizer<SharedResource> localizer,
            IAuditLogger? auditLogger = null) {
            _context = context;
            _localizer = localizer;
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        // GET: /Fandom/Details/5
        public async Task<IActionResult> Details(int? id, int? skip) {
            if (id == null) return NotFound();

            const int pageSize = 10;

            var fandom = await _context.Fandoms
                .AsNoTracking()
                .AsSplitQuery()
                .Include(f => f.Translations)
                .Include(f => f.ParentFandom).ThenInclude(p => p!.Translations)
                .Include(f => f.ChildFandoms).ThenInclude(c => c.Translations)
                .Include(f => f.FandomUsers)
                .FirstOrDefaultAsync(f => f.Id == id);

            if (fandom == null) return NotFound();

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAuthenticated = User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(userId);
            var isJoined = isAuthenticated && fandom.FandomUsers.Any(fu => fu.UserId == userId);

            bool showSexual = false;
            bool showViolence = false;
            if (isAuthenticated) {
                var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
                var isAdult = currentUser?.IsAdult() == true;
                showSexual = isAdult && currentUser!.ShowSexual;
                showViolence = isAdult && currentUser!.ShowViolence;
            }

            var basePostsQuery = _context.Posts
                .AsNoTracking()
                .Where(p => p.FandomId == fandom.Id);
            if (!isAuthenticated) {
                basePostsQuery = basePostsQuery.Where(p => p.IsPublic && !p.IsSexual && !p.IsViolence);
            } else {
                basePostsQuery = basePostsQuery.Where(p => (!p.IsSexual || showSexual) && (!p.IsViolence || showViolence));
            }

            var totalCount = await basePostsQuery.CountAsync();
            var resolvedSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
            if (resolvedSkip >= totalCount) {
                resolvedSkip = Math.Max(0, totalCount - pageSize);
            }

            var posts = await basePostsQuery
                .AsSplitQuery()
                .Include(p => p.PostImages).ThenInclude(pi => pi.Image)
                .OrderByDescending(p => p.CreatedAt)
                .Skip(resolvedSkip)
                .Take(pageSize)
                .ToListAsync();

            // 多階層パンくず用：最上位から直近の親までの祖先リストを取得
            var ancestors = new List<Fandom>();
            var current = fandom.ParentFandom;
            var visited = new HashSet<int> { fandom.Id };
            while (current != null && visited.Add(current.Id)) {
                ancestors.Insert(0, current);
                if (current.ParentFandomId == null) break;
                current = await _context.Fandoms
                    .AsNoTracking()
                    .Include(f => f.Translations)
                    .FirstOrDefaultAsync(f => f.Id == current.ParentFandomId.Value);
            }

            int descendantPostsCount;
            var countablePosts = _context.Posts.AsNoTracking();
            if (!isAuthenticated) {
                countablePosts = countablePosts.Where(p => p.IsPublic && !p.IsSexual && !p.IsViolence);
            } else {
                countablePosts = countablePosts.Where(p => (!p.IsSexual || showSexual) && (!p.IsViolence || showViolence));
            }
            if (fandom.Id == 1) {
                descendantPostsCount = await countablePosts.CountAsync();
            } else {
                var fandomParents = await _context.Fandoms
                    .AsNoTracking()
                    .Select(f => new { f.Id, f.ParentFandomId })
                    .ToListAsync();
                var targetIds = new HashSet<int> { fandom.Id };
                var queue = new Queue<int>();
                queue.Enqueue(fandom.Id);
                while (queue.Count > 0) {
                    var parentId = queue.Dequeue();
                    foreach (var child in fandomParents.Where(f => f.ParentFandomId == parentId)) {
                        if (targetIds.Add(child.Id)) queue.Enqueue(child.Id);
                    }
                }
                descendantPostsCount = await countablePosts.CountAsync(p => targetIds.Contains(p.FandomId));
            }

            var viewModel = new FandomDetailsViewModel {
                Fandom = fandom,
                IsJoined = isJoined,
                FandomPosts = posts,
                Ancestors = ancestors,
                FandomPostsDescendantCount = descendantPostsCount,
                Pagination = new PaginationViewModel {
                    Controller = "Fandom",
                    Action = "Details",
                    PageSize = pageSize,
                    TotalCount = totalCount,
                    Skip = resolvedSkip,
                    HasPrevious = resolvedSkip > 0,
                    HasNext = resolvedSkip + posts.Count < totalCount,
                    PreviousSkip = Math.Max(0, resolvedSkip - pageSize),
                    NextSkip = resolvedSkip + pageSize,
                    CurrentCount = posts.Count,
                    RouteValues = new Dictionary<string, string> {
                        ["id"] = fandom.Id.ToString()
                    }
                }
            };
            return View(viewModel);
        }

        // GET: /Fandom/Join/5
        // GETリクエストでの状態変更（CSRF）を防ぐため、界隈詳細画面へ誘導する
        [HttpGet]
        [Authorize]
        [ActionName(nameof(Join))]
        public IActionResult JoinGet(int id, string? returnUrl) {
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        // POST: /Fandom/Join/5
        // 子界隈に参加したら、親界隈にも自動的に参加する
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Join(int id, string? returnUrl) {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();

            var allFandoms = await _context.Fandoms.ToListAsync();
            var targetFandom = allFandoms.FirstOrDefault(f => f.Id == id);
            if (targetFandom == null) return NotFound();

            // 対象界隈とその全祖先界隈のIDを収集
            var fandomIdsToJoin = new HashSet<int> { id };
            CollectAncestorFandomIds(id, allFandoms, fandomIdsToJoin);

            var existingJoinedIds = (await _context.FandomUsers
                .Where(fu => fu.UserId == userId && fandomIdsToJoin.Contains(fu.FandomId))
                .Select(fu => fu.FandomId)
                .ToListAsync()).ToHashSet();

            foreach (var fId in fandomIdsToJoin) {
                if (!existingJoinedIds.Contains(fId)) {
                    _context.FandomUsers.Add(new FandomUser {
                        FandomId = fId,
                        UserId = userId
                    });
                }
            }

            await _context.SaveChangesAsync();

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        // POST: /Fandom/Leave/5
        // 親界隈から脱退したら、子界隈からも自動的に脱退する
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Leave(int id, string? returnUrl) {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();

            if (id == 1) return BadRequest();

            var allFandoms = await _context.Fandoms.ToListAsync();

            // 脱退対象
            var fandomIdsToLeave = new HashSet<int> { id };
            CollectDescendantFandomIds(id, allFandoms, fandomIdsToLeave);

            var memberships = await _context.FandomUsers
                .Where(fu => fu.UserId == userId && fandomIdsToLeave.Contains(fu.FandomId))
                .ToListAsync();

            if (memberships.Count > 0) {
                _context.FandomUsers.RemoveRange(memberships);
                await _context.SaveChangesAsync();
            }

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        // GET: /Fandom/Create
        [Authorize]
        public async Task<IActionResult> Create(int? parentId) {
            var viewModel = new FandomCreateViewModel {
                ParentFandomId = parentId,
                ParentFandoms = await _context.Fandoms
                    .AsNoTracking()
                    .Include(f => f.Translations)
                    .OrderBy(f => f.Id)
                    .ToListAsync()
            };
            return View(viewModel);
        }

        // POST: /Fandom/Create
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("Name,ParentFandomId")] FandomCreateViewModel model) {
            if (string.IsNullOrWhiteSpace(model.Name)) {
                ModelState.AddModelError("Name", _localizer["Fandom_Error_NameRequired"]);
            }

            if (model.ParentFandomId.HasValue &&
                !await _context.Fandoms.AnyAsync(f => f.Id == model.ParentFandomId.Value)) {
                ModelState.AddModelError("ParentFandomId", _localizer["Fandom_Error_ParentNotFound"]);
            }

            if (ModelState.IsValid) {
                var fandom = new Fandom {
                    Name = model.Name,
                    ParentFandomId = model.ParentFandomId
                };
                _context.Fandoms.Add(fandom);
                await _context.SaveChangesAsync();

                // 作成者を自動参加
                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (userId != null) {
                    _context.FandomUsers.Add(new FandomUser { FandomId = fandom.Id, UserId = userId });
                    await _context.SaveChangesAsync();
                }

                _auditLogger.LogContentMutation(HttpContext, "FandomCreated", userId, "Fandom", fandom.Id.ToString(), model.ParentFandomId.HasValue ? $"ParentFandomId={model.ParentFandomId.Value}" : null);

                return RedirectToAction(nameof(Details), new { id = fandom.Id });
            }

            model.ParentFandoms = await _context.Fandoms.ToListAsync();
            return View(model);
        }

        // 再帰的に全子孫界隈IDを取得するヘルパー
        private void CollectDescendantFandomIds(int parentId, List<Fandom> allFandoms, HashSet<int> result) {
            var children = allFandoms.Where(f => f.ParentFandomId == parentId).ToList();
            foreach (var child in children) {
                if (result.Add(child.Id)) {
                    CollectDescendantFandomIds(child.Id, allFandoms, result);
                }
            }
        }

        // 再帰的に全祖先界隈IDを取得するヘルパー
        private void CollectAncestorFandomIds(int childId, List<Fandom> allFandoms, HashSet<int> result) {
            var child = allFandoms.FirstOrDefault(f => f.Id == childId);
            if (child?.ParentFandomId == null) return;

            if (result.Add(child.ParentFandomId.Value)) {
                CollectAncestorFandomIds(child.ParentFandomId.Value, allFandoms, result);
            }
        }
    }
}
