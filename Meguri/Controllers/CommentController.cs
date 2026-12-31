using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Meguri.Data;
using Meguri.Models;
using Meguri.Services;
using Meguri.ViewModels.Comment;

namespace Meguri.Controllers {
    public class CommentController : Controller {
        private readonly ApplicationDbContext _context;
        private readonly IR2StorageService _r2StorageService;
        private readonly IImageProcessingService _imageProcessingService;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly INotificationService _notificationService;
        private readonly ILogger<CommentController> _logger;
        private readonly IAuditLogger _auditLogger;
        private const int MaxReplyDepth = 2;

        public CommentController(
            ApplicationDbContext context,
            IR2StorageService r2StorageService,
            IImageProcessingService imageProcessingService,
            IStringLocalizer<SharedResource> localizer,
            INotificationService? notificationService = null,
            ILogger<CommentController>? logger = null,
            IAuditLogger? auditLogger = null) {
            _context = context;
            _r2StorageService = r2StorageService;
            _imageProcessingService = imageProcessingService;
            _localizer = localizer;
            _notificationService = notificationService ?? new NotificationService(context);
            _logger = logger ?? NullLogger<CommentController>.Instance;
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        // POST: /Comment/Create
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(long? docId, long? imageId, long? parentId, string text, IFormFile? commentImage, string? returnUrl, bool useMarkdown = false) {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();

            if (string.IsNullOrWhiteSpace(text) && (commentImage == null || commentImage.Length == 0)) {
                return SafeRedirect(returnUrl, docId);
            }

            // 単独閲覧不可の画像単体コメントは受け付けない
            if (!docId.HasValue || imageId.HasValue) {
                return BadRequest();
            }

            var post = await _context.Posts.FirstOrDefaultAsync(p => p.Id == docId.Value);
            if (post == null) {
                return NotFound();
            }

            if (!await CanViewPostAsync(post, userId) || post.IsLocked) {
                return Forbid();
            }

            if (commentImage != null && commentImage.Length > ImageProcessingService.MaxInputSizeBytes) {
                TempData["CommentError"] = $"{commentImage.FileName}: {string.Format(_localizer["Image_Error_MaxSizeExceeded"].Value, commentImage.Length / 1024.0 / 1024.0)}";
                return SafeRedirect(returnUrl, docId);
            }

            if (parentId.HasValue) {
                var visited = new HashSet<long>();
                int parentDepth = 0;
                var currentId = parentId;
                while (currentId.HasValue) {
                    if (!visited.Add(currentId.Value)) {
                        return BadRequest();
                    }
                    var currentComment = await _context.Comments
                        .AsNoTracking()
                        .Where(c => c.Id == currentId.Value)
                        .Select(c => new { c.DocId, c.ParentId, c.IsDeleted })
                        .FirstOrDefaultAsync();
                    if (currentComment == null || currentComment.DocId != docId.Value) {
                        return BadRequest();
                    }
                    if (currentId.Value == parentId.Value && currentComment.IsDeleted) {
                        return BadRequest();
                    }
                    if (currentComment.ParentId.HasValue) {
                        parentDepth++;
                        if (parentDepth > MaxReplyDepth) {
                            return BadRequest();
                        }
                    }
                    currentId = currentComment.ParentId;
                }
            }

            // スレッド内の通し番号を計算
            var maxNum = await _context.Comments
                .Where(c => c.DocId == docId.Value)
                .Select(c => (int?)c.Number)
                .MaxAsync();
            int nextNumber = (maxNum ?? 0) + 1;

            var comment = new Comment {
                UserId = userId,
                DocId = docId,
                ImageId = null,
                ParentId = parentId,
                Number = nextNumber,
                Text = text ?? string.Empty,
                UseMarkdown = useMarkdown,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                IsDeleted = false
            };

            // 画像の添付
            if (commentImage != null && commentImage.Length > 0) {
                ProcessedImageResult processed;
                try {
                    processed = await _imageProcessingService.ProcessAndOptimizeImageAsync(commentImage);
                } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
                    TempData["CommentError"] = $"{commentImage.FileName}: {ex.Message}";
                    return SafeRedirect(returnUrl, docId);
                } catch (Exception ex) {
                    _logger.LogError(ex, "Unexpected error optimizing comment image for post {PostId}.", docId.Value);
                    TempData["CommentError"] = $"{commentImage.FileName}: {_localizer["Image_Error_UploadFailed"].Value}";
                    return SafeRedirect(returnUrl, docId);
                }

                try {
                    var storageKey = $"{userId}/{Guid.NewGuid():N}.webp";

                    using var uploadStream = new MemoryStream(processed.Data);
                    await _r2StorageService.UploadFileAsync(uploadStream, storageKey, processed.ContentType);

                    var img = new Image {
                        UserId = userId,
                        Name = Path.GetFileNameWithoutExtension(commentImage.FileName) + ".webp",
                        StorageKey = storageKey,
                        ContentType = processed.ContentType,
                        FileSize = processed.FileSize,
                        Width = processed.Width,
                        Height = processed.Height
                    };
                    img.UserImages.Add(new UserImage {
                        UserId = userId,
                        Image = img
                    });
                    _context.Images.Add(img);
                    await _context.SaveChangesAsync();

                    comment.CommentImages.Add(new CommentImage {
                        ImageId = img.Id,
                        DisplayOrder = 0
                    });
                } catch (Exception ex) {
                    _logger.LogError(ex, "Failed to upload comment image to storage for post {PostId}.", docId.Value);
                    TempData["CommentError"] = $"{commentImage.FileName}: {_localizer["Image_Error_UploadFailed"].Value}";
                    return SafeRedirect(returnUrl, docId);
                }
            }

            _context.Comments.Add(comment);
            post.CommentCount++;
            post.LastCommentedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            _auditLogger.LogContentMutation(HttpContext, "CommentCreated", userId, "Comment", comment.Id.ToString(), $"PostId={docId.Value}");
            await _notificationService.NotifyCommentCreatedAsync(comment);

            return SafeRedirect(returnUrl, docId);
        }

        // GET: /Comment/Edit/5
        [HttpGet]
        [Authorize]
        public async Task<IActionResult> Edit(long id, string? returnUrl) {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();

            var comment = await _context.Comments.FirstOrDefaultAsync(c => c.Id == id);
            if (comment == null) return NotFound();
            if (comment.UserId != userId) return Forbid();
            if (comment.IsDeleted) return NotFound();

            return View(new EditCommentViewModel {
                Id = comment.Id,
                ReturnUrl = ResolveReturnUrl(comment, returnUrl),
                Text = comment.Text,
                UseMarkdown = comment.UseMarkdown
            });
        }

        // POST: /Comment/Edit/5
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(long id, EditCommentViewModel model) {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();
            if (id != model.Id) return BadRequest();

            var comment = await _context.Comments.FirstOrDefaultAsync(c => c.Id == id);
            if (comment == null) return NotFound();
            if (comment.UserId != userId) return Forbid();
            if (comment.IsDeleted) return NotFound();

            var resolvedReturnUrl = ResolveReturnUrl(comment, model.ReturnUrl);
            if (!ModelState.IsValid) {
                model.ReturnUrl = resolvedReturnUrl;
                return View(model);
            }

            comment.Text = model.Text;
            comment.UseMarkdown = model.UseMarkdown;
            comment.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            _auditLogger.LogContentMutation(HttpContext, "CommentUpdated", userId, "Comment", comment.Id.ToString(), comment.DocId.HasValue ? $"PostId={comment.DocId.Value}" : null);

            var redirectUrl = resolvedReturnUrl.Contains('#')
                ? resolvedReturnUrl
                : $"{resolvedReturnUrl}#comment-{comment.Id}";
            return Redirect(redirectUrl);
        }

        // POST: /Comment/Delete/5
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Delete(long id, string? returnUrl) {
            var comment = await _context.Comments.FindAsync(id);
            if (comment != null) {
                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (comment.UserId == userId || User.IsInRole("Admin")) {
                    var ownerUserId = comment.UserId;
                    var commentDocId = comment.DocId;
                    comment.IsDeleted = true;
                    comment.Text = string.Empty;
                    await _context.SaveChangesAsync();
                    if (ownerUserId != userId && User.IsInRole("Admin")) {
                        _auditLogger.LogModeration(HttpContext, "AdminCommentDeleted", userId, "Comment", comment.Id.ToString(), $"OwnerUserId={ownerUserId};PostId={commentDocId}", LogLevel.Warning);
                    } else {
                        _auditLogger.LogContentMutation(HttpContext, "CommentDeleted", userId, "Comment", comment.Id.ToString(), commentDocId.HasValue ? $"PostId={commentDocId.Value}" : null);
                    }
                    await _notificationService.HandleCommentDeletedAsync(comment.Id);
                }
            }

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            return RedirectToAction("Index", "Home");
        }

        private IActionResult SafeRedirect(string? returnUrl, long? docId) {
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            if (docId.HasValue) {
                return RedirectToAction("Details", "Post", new { id = docId.Value });
            }
            return RedirectToAction("Index", "Home");
        }

        private async Task<bool> CanViewPostAsync(Post post, string userId) {
            if (post.UserId == userId || User.IsInRole("Admin")) {
                return true;
            }
            if (!post.IsSexual && !post.IsViolence) {
                return true;
            }
            var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
            if (currentUser == null || currentUser.IsWithdrawn || !currentUser.IsAdult()) {
                return false;
            }
            return (!post.IsSexual || currentUser.ShowSexual) && (!post.IsViolence || currentUser.ShowViolence);
        }

        private string ResolveReturnUrl(Comment comment, string? returnUrl) {
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return returnUrl;
            }
            if (comment.DocId.HasValue) {
                return Url.Action("Details", "Post", new { id = comment.DocId.Value }) ?? "/";
            }
            return Url.Action("Index", "Home") ?? "/";
        }
    }
}
