using System;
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

namespace Meguri.Controllers {
    public class ReactionController : Controller {
        private readonly ApplicationDbContext _context;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly INotificationService _notificationService;

        public ReactionController(
            ApplicationDbContext context,
            IStringLocalizer<SharedResource> localizer,
            INotificationService? notificationService = null) {
            _context = context;
            _localizer = localizer;
            _notificationService = notificationService ?? new NotificationService(context);
        }

        // POST: /Reaction/Toggle
        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Toggle(string targetType, long targetId, int reactionType) {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) {
                return Unauthorized();
            }

            if (!Enum.IsDefined(typeof(ReactionType), reactionType)) {
                return BadRequest(_localizer["Reaction_Error_InvalidReactionType"].Value);
            }

            var type = (ReactionType)reactionType;

            var query = _context.Reactions.Where(r => r.Type == type);
            Reaction? existingReaction = null;

            if (targetType == "Post") {
                var post = await _context.Posts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == targetId);
                if (post == null) {
                    return NotFound();
                }
                if (!await CanViewPostAsync(post, userId)) {
                    return Forbid();
                }
                query = query.Where(r => r.PostId == targetId);
                existingReaction = await query.FirstOrDefaultAsync(r => r.UserId == userId);
            } else if (targetType == "Image") {
                var image = await _context.Images.AsNoTracking().FirstOrDefaultAsync(i => i.Id == targetId);
                if (image == null) {
                    return NotFound();
                }
                if (!await CanViewImageAsync(image, userId)) {
                    return Forbid();
                }
                query = query.Where(r => r.ImageId == targetId);
                existingReaction = await query.FirstOrDefaultAsync(r => r.UserId == userId);
            } else if (targetType == "Comment") {
                var comment = await _context.Comments
                    .AsNoTracking()
                    .Include(c => c.Post)
                    .FirstOrDefaultAsync(c => c.Id == targetId);
                if (comment == null || comment.IsDeleted || comment.Post == null) {
                    return NotFound();
                }
                if (!await CanViewPostAsync(comment.Post, userId)) {
                    return Forbid();
                }
                query = query.Where(r => r.CommentId == targetId);
                existingReaction = await query.FirstOrDefaultAsync(r => r.UserId == userId);
            } else if (targetType == "Message") {
                var message = await _context.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == targetId);
                if (message == null || message.IsDeleted) {
                    return NotFound();
                }
                var isMember = await _context.ConversationMembers
                    .AsNoTracking()
                    .AnyAsync(cm => cm.ConversationId == message.ConversationId && cm.UserId == userId);
                if (!isMember) {
                    return Forbid();
                }
                query = query.Where(r => r.MessageId == targetId);
                existingReaction = await query.FirstOrDefaultAsync(r => r.UserId == userId);
            } else {
                return BadRequest(_localizer["Reaction_Error_InvalidTargetType"].Value);
            }

            bool hasReacted;
            if (existingReaction != null) {
                _context.Reactions.Remove(existingReaction);
                hasReacted = false;
            } else {
                var reaction = new Reaction {
                    UserId = userId,
                    Type = type,
                    CreatedAt = DateTime.UtcNow,
                    PostId = targetType == "Post" ? targetId : null,
                    ImageId = targetType == "Image" ? targetId : null,
                    CommentId = targetType == "Comment" ? targetId : null,
                    MessageId = targetType == "Message" ? targetId : null,
                };
                _context.Reactions.Add(reaction);
                hasReacted = true;
            }

            await _context.SaveChangesAsync();
            await _notificationService.NotifyReactionToggledAsync(userId, targetType, targetId, type, hasReacted);

            // 新しいリアクション件数を取得
            int count;
            if (targetType == "Post") {
                count = await _context.Reactions.CountAsync(r => r.PostId == targetId && r.Type == type);
            } else if (targetType == "Image") {
                count = await _context.Reactions.CountAsync(r => r.ImageId == targetId && r.Type == type);
            } else if (targetType == "Comment") {
                count = await _context.Reactions.CountAsync(r => r.CommentId == targetId && r.Type == type);
            } else {
                count = await _context.Reactions.CountAsync(r => r.MessageId == targetId && r.Type == type);
            }

            return Json(new {
                success = true,
                hasReacted = hasReacted,
                count = count
            });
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

        private async Task<bool> CanViewImageAsync(Image image, string userId) {
            if (image.UserId == userId || User.IsInRole("Admin")) {
                return true;
            }
            var attachedPosts = await _context.PostImages
                .AsNoTracking()
                .Where(pi => pi.ImageId == image.Id)
                .Select(pi => pi.Post)
                .ToListAsync();
            foreach (var post in attachedPosts) {
                if (await CanViewPostAsync(post, userId)) {
                    return true;
                }
            }
            return false;
        }
    }
}
