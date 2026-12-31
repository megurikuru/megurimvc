using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Moderation;
using Meguri.ViewModels.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meguri.Controllers {
    [Authorize(Roles = ModerationConf.AdminRoleName)]
    public class ModerationController : Controller {
        private const int DefaultPageSize = 20;

        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly ILogger<ModerationController> _logger;
        private readonly IAuditLogger _auditLogger;

        public ModerationController(
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            IStringLocalizer<SharedResource> localizer,
            ILogger<ModerationController>? logger = null,
            IAuditLogger? auditLogger = null) {
            _context = context;
            _userManager = userManager;
            _localizer = localizer;
            _logger = logger ?? NullLogger<ModerationController>.Instance;
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        [HttpGet]
        public async Task<IActionResult> Index(string filter = "open", int? skip = null) {
            var normalizedFilter = string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase) ? "all" : "open";
            var openCount = await _context.ModerationReports.CountAsync(r => r.Status == ModerationReportStatus.Open);

            var query = _context.ModerationReports.AsNoTracking();
            if (normalizedFilter == "open") {
                query = query.Where(r => r.Status == ModerationReportStatus.Open);
            }

            var totalCount = await query.CountAsync();
            var resolvedSkip = skip.HasValue && skip.Value > 0 ? skip.Value : 0;
            if (totalCount > 0 && resolvedSkip >= totalCount) {
                resolvedSkip = ((totalCount - 1) / DefaultPageSize) * DefaultPageSize;
            }

            var reports = await query
                .Include(r => r.TargetUser)
                .Include(r => r.ReporterUser)
                .Include(r => r.ResolvedByUser)
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .Skip(resolvedSkip)
                .Take(DefaultPageSize)
                .ToListAsync();

            var viewModel = new ModerationIndexViewModel {
                Filter = normalizedFilter,
                OpenCount = openCount,
                Reports = reports,
                Pagination = new PaginationViewModel {
                    Controller = "Moderation",
                    Action = "Index",
                    PageSize = DefaultPageSize,
                    TotalCount = totalCount,
                    Skip = resolvedSkip,
                    HasPrevious = resolvedSkip > 0,
                    HasNext = resolvedSkip + reports.Count < totalCount,
                    PreviousSkip = Math.Max(0, resolvedSkip - DefaultPageSize),
                    NextSkip = resolvedSkip + DefaultPageSize,
                    CurrentCount = reports.Count,
                    RouteValues = new Dictionary<string, string> { ["filter"] = normalizedFilter }
                }
            };

            return View(viewModel);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateReportStatus(long id, ModerationReportStatus status, string filter = "open", int? skip = null) {
            var adminUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(adminUserId)) {
                return Challenge();
            }
            if (!Enum.IsDefined(status)) {
                return BadRequest();
            }

            var report = await _context.ModerationReports.FirstOrDefaultAsync(r => r.Id == id);
            if (report == null) {
                return NotFound();
            }

            report.Status = status;
            if (status == ModerationReportStatus.Open) {
                report.ResolvedByUserId = null;
                report.ResolvedAt = null;
            } else {
                report.ResolvedByUserId = adminUserId;
                report.ResolvedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();
            _auditLogger.LogModeration(HttpContext, "ReportStatusUpdated", adminUserId, "ModerationReport", report.Id.ToString(), $"Status={status};TargetType={report.TargetType};TargetId={report.TargetId}");
            TempData["ModerationNotice"] = _localizer["Moderation_ReportStatusUpdated"].Value;

            var normalizedFilter = string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase) ? "all" : "open";
            return RedirectToAction(nameof(Index), new { filter = normalizedFilter, skip });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SuspendUser(string userId, string? returnUrl = null) {
            var adminUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(adminUserId)) {
                return Challenge();
            }
            if (string.IsNullOrWhiteSpace(userId)) {
                return BadRequest();
            }

            var targetUser = await _userManager.FindByIdAsync(userId);
            if (targetUser == null || targetUser.IsWithdrawn) {
                return NotFound();
            }

            var fallbackUrl = !string.IsNullOrWhiteSpace(targetUser.UserName)
                ? $"/Profile/{Uri.EscapeDataString(targetUser.UserName)}"
                : "/Moderation";

            if (targetUser.Id == adminUserId || await _userManager.IsInRoleAsync(targetUser, ModerationConf.AdminRoleName)) {
                TempData["ModerationNotice"] = _localizer["Moderation_CannotSuspendAdmin"].Value;
                return Redirect(GetSafeReturnUrl(returnUrl, fallbackUrl));
            }

            targetUser.IsSuspended = true;
            targetUser.SuspendedAt = DateTime.UtcNow;
            await _userManager.UpdateAsync(targetUser);
            await _userManager.SetLockoutEnabledAsync(targetUser, true);
            await _userManager.SetLockoutEndDateAsync(targetUser, DateTimeOffset.MaxValue);
            await _userManager.UpdateSecurityStampAsync(targetUser);

            _logger.LogWarning("Admin '{AdminId}' suspended user '{TargetUserId}' ({TargetUserName}).", adminUserId, targetUser.Id, targetUser.UserName);
            _auditLogger.LogModeration(HttpContext, "UserSuspended", adminUserId, "User", targetUser.Id, level: LogLevel.Warning);
            TempData["ModerationNotice"] = _localizer["Moderation_UserSuspended"].Value;

            return Redirect(GetSafeReturnUrl(returnUrl, fallbackUrl));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UnsuspendUser(string userId, string? returnUrl = null) {
            var adminUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(adminUserId)) {
                return Challenge();
            }
            if (string.IsNullOrWhiteSpace(userId)) {
                return BadRequest();
            }

            var targetUser = await _userManager.FindByIdAsync(userId);
            if (targetUser == null || targetUser.IsWithdrawn) {
                return NotFound();
            }

            targetUser.IsSuspended = false;
            targetUser.SuspendedAt = null;
            await _userManager.UpdateAsync(targetUser);
            await _userManager.SetLockoutEndDateAsync(targetUser, null);
            await _userManager.ResetAccessFailedCountAsync(targetUser);
            await _userManager.UpdateSecurityStampAsync(targetUser);

            _logger.LogInformation("Admin '{AdminId}' unsuspended user '{TargetUserId}' ({TargetUserName}).", adminUserId, targetUser.Id, targetUser.UserName);
            _auditLogger.LogModeration(HttpContext, "UserUnsuspended", adminUserId, "User", targetUser.Id);
            TempData["ModerationNotice"] = _localizer["Moderation_UserUnsuspended"].Value;

            var fallbackUrl = !string.IsNullOrWhiteSpace(targetUser.UserName)
                ? $"/Profile/{Uri.EscapeDataString(targetUser.UserName)}"
                : "/Moderation";
            return Redirect(GetSafeReturnUrl(returnUrl, fallbackUrl));
        }

        private string GetSafeReturnUrl(string? returnUrl, string fallbackUrl) {
            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return returnUrl;
            }
            if (!string.IsNullOrWhiteSpace(fallbackUrl) && Url.IsLocalUrl(fallbackUrl)) {
                return fallbackUrl;
            }
            return "/Moderation";
        }
    }
}
