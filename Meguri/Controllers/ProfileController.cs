using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.Validation;
using Meguri.ViewModels.Profile;
using Meguri.ViewModels.Shared;
using Microsoft.AspNetCore.Identity;

namespace Meguri.Controllers {
    public class ProfileController : Controller {
        private readonly ApplicationDbContext _context;
        private readonly ILookupNormalizer _normalizer;

        public ProfileController(ApplicationDbContext context, ILookupNormalizer normalizer) {
            _context = context;
            _normalizer = normalizer;
        }

        // GET: /Profile/{userName} or /Profile/Details/{userName}
        public async Task<IActionResult> Details(string? id, int? skip) {
            if (string.IsNullOrEmpty(id)) return NotFound();
            const int pageSize = 10;

            var normalizedName = _normalizer.NormalizeName(id);
            var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedUserName == normalizedName && !u.IsWithdrawn);
            if (user == null) return NotFound();

            var viewerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAuthenticated = User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(viewerId);
            var isOwner = isAuthenticated && viewerId == user.Id;
            var isAdmin = isAuthenticated && User.IsInRole(ModerationConf.AdminRoleName);
            if (!user.IsProfilePublic && !isAuthenticated) return NotFound();

            if (UserNamePolicy.IsValid(user.UserName)) {
                var canonicalPath = Url.RouteUrl("profile", new { id = user.UserName })
                    ?? throw new InvalidOperationException("Could not generate the profile URL.");
                if (!string.Equals(Request.PathBase + Request.Path, canonicalPath, StringComparison.Ordinal)) {
                    return LocalRedirect(canonicalPath + Request.QueryString);
                }
            }

            var isTargetAdmin = false;
            if (isAdmin && !isOwner) {
                isTargetAdmin = await (
                    from ur in _context.UserRoles.AsNoTracking()
                    join r in _context.Roles.AsNoTracking() on ur.RoleId equals r.Id
                    where ur.UserId == user.Id && r.NormalizedName == "ADMIN"
                    select ur.UserId
                ).AnyAsync();
            }

            var query = _context.Posts.AsNoTracking().Where(p => p.UserId == user.Id);
            if (!isOwner && !isAdmin) {
                query = query.Where(p => p.IsPublic);
                if (!isAuthenticated) {
                    query = query.Where(p => !p.IsSexual && !p.IsViolence);
                } else {
                    var viewer = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == viewerId);
                    var isAdult = viewer?.IsAdult() == true;
                    var showSexual = isAdult && viewer!.ShowSexual;
                    var showViolence = isAdult && viewer!.ShowViolence;
                    query = query.Where(p => (!p.IsSexual || showSexual) && (!p.IsViolence || showViolence));
                }
            }

            var totalCount = await query.CountAsync();
            var resolvedSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
            if (totalCount > 0 && resolvedSkip >= totalCount) {
                resolvedSkip = ((totalCount - 1) / pageSize) * pageSize;
            }

            var posts = await query
                .AsSplitQuery()
                .Include(p => p.User)
                .Include(p => p.Fandom).ThenInclude(f => f.Translations)
                .Include(p => p.PostImages).ThenInclude(pi => pi.Image)
                .Include(p => p.PostTags).ThenInclude(pt => pt.Tag)
                .Include(p => p.PostTags).ThenInclude(pt => pt.TagConcept).ThenInclude(tc => tc.Tags)
                .Include(p => p.Reactions)
                .OrderByDescending(p => p.IsPinned)
                .ThenByDescending(p => p.CreatedAt)
                .Skip(resolvedSkip)
                .Take(pageSize)
                .ToListAsync();

            var viewModel = new ProfileDetailsViewModel {
                Profile = user,
                IsOwner = isOwner,
                IsViewerAdmin = isAdmin,
                CanSuspendTarget = isAdmin && !isOwner && !isTargetAdmin,
                CanReportProfile = isAuthenticated && !isOwner,
                ExternalUrls = user.ExternalUrls
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Take(5)
                    .ToList(),
                Posts = posts,
                Pagination = new PaginationViewModel {
                    Controller = "Profile",
                    Action = "Details",
                    PageSize = pageSize,
                    TotalCount = totalCount,
                    Skip = resolvedSkip,
                    HasPrevious = resolvedSkip > 0,
                    HasNext = resolvedSkip + posts.Count < totalCount,
                    PreviousSkip = Math.Max(0, resolvedSkip - pageSize),
                    NextSkip = resolvedSkip + pageSize,
                    CurrentCount = posts.Count,
                    RouteValues = new Dictionary<string, string> { ["id"] = user.UserName ?? "" }
                }
            };
            return View(viewModel);
        }
    }
}
