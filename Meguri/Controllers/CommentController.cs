using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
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
        private const int MaxReplyDepth = 2;

        public CommentController(
            ApplicationDbContext context,
            IR2StorageService r2StorageService,
            IImageProcessingService imageProcessingService,
            IStringLocalizer<SharedResource> localizer,
            INotificationService? notificationService = null) {
            _context = context;
            _r2StorageService = r2StorageService;
            _imageProcessingService = imageProcessingService;
            _localizer = localizer;
            _notificationService = notificationService ?? new NotificationService(context);
        }

        // POST: /Comment/Create
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(long? docId, long? imageId, long? parentId, string text, IFormFile? commentImage, string? returnUrl, bool useMarkdown = false) {
            if (string.IsNullOrWhiteSpace(text) && commentImage == null) {
                return Redirect(returnUrl ?? "/");
            }

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Challenge();

            if (commentImage != null && commentImage.Length > ImageProcessingService.MaxInputSizeBytes) {
                TempData["CommentError"] = $"{commentImage.FileName}: {string.Format(_localizer["Image_Error_MaxSizeExceeded"].Value, commentImage.Length / 1024.0 / 1024.0)}";
                if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                    return Redirect(returnUrl);
                }
                if (docId.HasValue) return RedirectToAction("Details", "Post", new { id = docId.Value });
                if (imageId.HasValue) return RedirectToAction("Details", "Image", new { id = imageId.Value });
                return RedirectToAction("Index", "Home");
            }

            if (parentId.HasValue) {
                int parentDepth = 0;
                var currentId = parentId;
                while (currentId.HasValue && parentDepth <= MaxReplyDepth) {
                    var grandParentId = await _context.Comments
                        .Where(c => c.Id == currentId.Value)
                        .Select(c => c.ParentId)
                        .FirstOrDefaultAsync();
                    if (grandParentId.HasValue) parentDepth++;
                    currentId = grandParentId;
                }
                if (parentDepth > MaxReplyDepth) {
                    return BadRequest();
                }
            }

            // スレッド内の通し番号を計算
            int nextNumber = 1;
            if (docId.HasValue) {
                var maxNum = await _context.Comments
                    .Where(c => c.DocId == docId.Value)
                    .Select(c => (int?)c.Number)
                    .MaxAsync();
                nextNumber = (maxNum ?? 0) + 1;
            } else if (imageId.HasValue) {
                var maxNum = await _context.Comments
                    .Where(c => c.ImageId == imageId.Value)
                    .Select(c => (int?)c.Number)
                    .MaxAsync();
                nextNumber = (maxNum ?? 0) + 1;
            }

            var comment = new Comment {
                UserId = userId,
                DocId = docId,
                ImageId = imageId,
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
                try {
                    var processed = await _imageProcessingService.ProcessAndOptimizeImageAsync(commentImage);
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
                    TempData["CommentError"] = $"{commentImage.FileName}: {ex.Message}";
                    if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                        return Redirect(returnUrl);
                    }
                    if (docId.HasValue) return RedirectToAction("Details", "Post", new { id = docId.Value });
                    if (imageId.HasValue) return RedirectToAction("Details", "Image", new { id = imageId.Value });
                    return RedirectToAction("Index", "Home");
                }
            }

            _context.Comments.Add(comment);

            // PostのCommentCountとLastCommentedAtを更新
            if (docId.HasValue) {
                var post = await _context.Posts.FindAsync(docId.Value);
                if (post != null) {
                    post.CommentCount++;
                    post.LastCommentedAt = DateTime.UtcNow;
                }
            }

            await _context.SaveChangesAsync();
            await _notificationService.NotifyCommentCreatedAsync(comment);

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }

            if (docId.HasValue) return RedirectToAction("Details", "Post", new { id = docId.Value });
            if (imageId.HasValue) return RedirectToAction("Details", "Image", new { id = imageId.Value });
            return RedirectToAction("Index", "Home");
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
                    comment.IsDeleted = true;
                    comment.Text = string.Empty;
                    await _context.SaveChangesAsync();
                    await _notificationService.HandleCommentDeletedAsync(comment.Id);
                }
            }

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            }
            return RedirectToAction("Index", "Home");
        }

        private string ResolveReturnUrl(Comment comment, string? returnUrl) {
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) {
                return returnUrl;
            }
            if (comment.DocId.HasValue) {
                return Url.Action("Details", "Post", new { id = comment.DocId.Value }) ?? "/";
            }
            if (comment.ImageId.HasValue) {
                return Url.Action("Details", "Image", new { id = comment.ImageId.Value }) ?? "/";
            }
            return Url.Action("Index", "Home") ?? "/";
        }
    }
}
