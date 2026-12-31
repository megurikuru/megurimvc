using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Moderation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Meguri.Controllers {
    [Authorize]
    public class ReportController : Controller {
        private readonly ApplicationDbContext _context;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly IAuditLogger _auditLogger;

        public ReportController(
            ApplicationDbContext context,
            IStringLocalizer<SharedResource> localizer,
            IAuditLogger? auditLogger = null) {
            _context = context;
            _localizer = localizer;
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        [HttpGet]
        public async Task<IActionResult> Create(string? targetType, string? targetId, string? returnUrl = null) {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(currentUserId)) {
                return Challenge();
            }

            if (string.IsNullOrWhiteSpace(targetType)
                || string.IsNullOrWhiteSpace(targetId)
                || !Enum.TryParse<ModerationTargetType>(targetType, ignoreCase: true, out var parsedType)
                || !Enum.IsDefined(parsedType)) {
                return BadRequest();
            }

            var resolved = await ResolveTargetAsync(parsedType, targetId, currentUserId);
            if (resolved.Status == TargetResolutionStatus.NotFound) {
                return NotFound();
            }
            if (resolved.Status == TargetResolutionStatus.Forbidden) {
                return Forbid();
            }
            if (resolved.Status == TargetResolutionStatus.SelfTarget) {
                TempData["ModerationNotice"] = _localizer["Report_CannotReportSelf"].Value;
                return Redirect(GetSafeReturnUrl(returnUrl, resolved.TargetUrl));
            }

            var model = new ReportCreateViewModel {
                TargetType = parsedType,
                TargetId = resolved.CanonicalTargetId,
                TargetSummary = resolved.TargetSummary,
                TargetUrl = resolved.TargetUrl,
                ReturnUrl = GetSafeReturnUrl(returnUrl, resolved.TargetUrl),
                Reason = ModerationReportReason.Spam
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(WriteRateLimitConf.PolicyName)]
        public async Task<IActionResult> Create(ReportCreateViewModel model) {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(currentUserId)) {
                return Challenge();
            }

            if (!Enum.IsDefined(model.TargetType) || !Enum.IsDefined(model.Reason)) {
                return BadRequest();
            }

            var resolved = await ResolveTargetAsync(model.TargetType, model.TargetId, currentUserId);
            if (resolved.Status == TargetResolutionStatus.NotFound) {
                return NotFound();
            }
            if (resolved.Status == TargetResolutionStatus.Forbidden) {
                return Forbid();
            }
            if (resolved.Status == TargetResolutionStatus.SelfTarget) {
                TempData["ModerationNotice"] = _localizer["Report_CannotReportSelf"].Value;
                return Redirect(GetSafeReturnUrl(model.ReturnUrl, resolved.TargetUrl));
            }

            model.TargetId = resolved.CanonicalTargetId;
            model.TargetSummary = resolved.TargetSummary;
            model.TargetUrl = resolved.TargetUrl;
            model.ReturnUrl = GetSafeReturnUrl(model.ReturnUrl, resolved.TargetUrl);

            if (!ModelState.IsValid) {
                return View(model);
            }

            var alreadyOpen = await _context.ModerationReports.AnyAsync(r =>
                r.ReporterUserId == currentUserId
                && r.TargetType == model.TargetType
                && r.TargetId == resolved.CanonicalTargetId
                && r.Status == ModerationReportStatus.Open);

            if (alreadyOpen) {
                TempData["ModerationNotice"] = _localizer["Report_AlreadySubmitted"].Value;
                return Redirect(model.ReturnUrl);
            }

            var report = new ModerationReport {
                TargetType = model.TargetType,
                TargetId = resolved.CanonicalTargetId,
                TargetUrl = resolved.TargetUrl,
                TargetSummary = resolved.TargetSummary,
                TargetUserId = resolved.TargetUserId,
                ReporterUserId = currentUserId,
                Reason = model.Reason,
                Details = (model.Details ?? string.Empty).Trim(),
                Status = ModerationReportStatus.Open
            };

            _context.ModerationReports.Add(report);
            await _context.SaveChangesAsync();
            _auditLogger.LogModeration(HttpContext, "ReportSubmitted", currentUserId, model.TargetType.ToString(), resolved.CanonicalTargetId, $"ReportId={report.Id};Reason={model.Reason}");

            TempData["ModerationNotice"] = _localizer["Report_Submitted"].Value;
            return Redirect(model.ReturnUrl);
        }

        private string GetSafeReturnUrl(string? returnUrl, string fallbackUrl) {
            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return returnUrl;
            }
            if (!string.IsNullOrWhiteSpace(fallbackUrl) && Url.IsLocalUrl(fallbackUrl)) {
                return fallbackUrl;
            }
            return "/";
        }

        private async Task<bool> CanViewerAccessPostAsync(Post post, string currentUserId) {
            if (post.UserId == currentUserId || User.IsInRole(ModerationConf.AdminRoleName)) {
                return true;
            }
            if (!post.IsSexual && !post.IsViolence) {
                return true;
            }

            var viewer = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == currentUserId);
            if (viewer == null || viewer.IsWithdrawn || !viewer.IsAdult()) {
                return false;
            }
            if (post.IsSexual && !viewer.ShowSexual) {
                return false;
            }
            if (post.IsViolence && !viewer.ShowViolence) {
                return false;
            }
            return true;
        }

        private static string Truncate(string? value, int maxLength) {
            if (string.IsNullOrWhiteSpace(value)) {
                return string.Empty;
            }
            var normalized = value.Replace("\r", " ").Replace("\n", " ").Trim();
            return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
        }

        private async Task<ResolvedReportTarget> ResolveTargetAsync(ModerationTargetType targetType, string? targetId, string currentUserId) {
            if (string.IsNullOrWhiteSpace(targetId)) {
                return ResolvedReportTarget.NotFound();
            }

            var trimmedId = targetId.Trim();
            switch (targetType) {
                case ModerationTargetType.Post: {
                    if (!long.TryParse(trimmedId, out var postId)) {
                        return ResolvedReportTarget.NotFound();
                    }
                    var post = await _context.Posts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == postId);
                    if (post == null) {
                        return ResolvedReportTarget.NotFound();
                    }
                    if (!await CanViewerAccessPostAsync(post, currentUserId)) {
                        return ResolvedReportTarget.Forbidden();
                    }
                    var targetUrl = $"/Post/Details/{post.Id}";
                    if (post.UserId == currentUserId) {
                        return ResolvedReportTarget.Self(targetUrl);
                    }
                    var summarySource = !string.IsNullOrWhiteSpace(post.Subject) ? post.Subject : post.Body;
                    var summary = Truncate(summarySource, 200);
                    if (string.IsNullOrEmpty(summary)) {
                        summary = $"#{post.Id}";
                    }
                    return ResolvedReportTarget.Success(post.Id.ToString(), targetUrl, summary, post.UserId);
                }

                case ModerationTargetType.Comment: {
                    if (!long.TryParse(trimmedId, out var commentId)) {
                        return ResolvedReportTarget.NotFound();
                    }
                    var comment = await _context.Comments
                        .AsNoTracking()
                        .Include(c => c.Post)
                        .FirstOrDefaultAsync(c => c.Id == commentId);
                    if (comment == null || comment.IsDeleted || !comment.DocId.HasValue || comment.Post == null) {
                        return ResolvedReportTarget.NotFound();
                    }
                    if (!await CanViewerAccessPostAsync(comment.Post, currentUserId)) {
                        return ResolvedReportTarget.Forbidden();
                    }
                    var targetUrl = $"/Post/Details/{comment.DocId.Value}#comment-{comment.Id}";
                    if (comment.UserId == currentUserId) {
                        return ResolvedReportTarget.Self(targetUrl);
                    }
                    var bodySnippet = Truncate(comment.Text, 160);
                    var summary = string.IsNullOrEmpty(bodySnippet)
                        ? $">>{comment.Number}"
                        : Truncate($">>{comment.Number} {bodySnippet}", 200);
                    return ResolvedReportTarget.Success(comment.Id.ToString(), targetUrl, summary, comment.UserId);
                }

                case ModerationTargetType.User: {
                    var targetUser = await _context.Users
                        .AsNoTracking()
                        .FirstOrDefaultAsync(u => u.Id == trimmedId && !u.IsWithdrawn);
                    if (targetUser == null) {
                        return ResolvedReportTarget.NotFound();
                    }
                    var targetUrl = !string.IsNullOrWhiteSpace(targetUser.UserName)
                        ? $"/Profile/{Uri.EscapeDataString(targetUser.UserName)}"
                        : "/";
                    if (targetUser.Id == currentUserId) {
                        return ResolvedReportTarget.Self(targetUrl);
                    }
                    var summary = Truncate(targetUser.UserName ?? targetUser.Id, 200);
                    return ResolvedReportTarget.Success(targetUser.Id, targetUrl, summary, targetUser.Id);
                }

                default:
                    return ResolvedReportTarget.NotFound();
            }
        }

        private enum TargetResolutionStatus {
            Ok,
            NotFound,
            Forbidden,
            SelfTarget
        }

        private sealed record ResolvedReportTarget(
            TargetResolutionStatus Status,
            string CanonicalTargetId,
            string TargetUrl,
            string TargetSummary,
            string? TargetUserId) {
            public static ResolvedReportTarget NotFound() => new(TargetResolutionStatus.NotFound, string.Empty, "/", string.Empty, null);
            public static ResolvedReportTarget Forbidden() => new(TargetResolutionStatus.Forbidden, string.Empty, "/", string.Empty, null);
            public static ResolvedReportTarget Self(string targetUrl) => new(TargetResolutionStatus.SelfTarget, string.Empty, targetUrl, string.Empty, null);
            public static ResolvedReportTarget Success(string id, string url, string summary, string? targetUserId) =>
                new(TargetResolutionStatus.Ok, id, url, summary, targetUserId);
        }
    }
}
