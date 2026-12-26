using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meguri.Data;
using Meguri.Models;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Services {
    public class NotificationService : INotificationService {
        public const int MaxNotificationsPerUser = 500;
        public const int ReadRetentionDays = 90;

        private readonly ApplicationDbContext _context;
        private readonly Dictionary<string, bool> _hasUnreadCache = new(StringComparer.Ordinal);

        public NotificationService(ApplicationDbContext context) {
            _context = context;
        }

        public async Task<bool> HasUnreadAsync(string? userId, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(userId)) {
                return false;
            }

            if (_hasUnreadCache.TryGetValue(userId, out var cached)) {
                return cached;
            }

            var hasUnread = await _context.Notifications
                .AsNoTracking()
                .AnyAsync(n => n.RecipientUserId == userId && !n.IsRead, cancellationToken);

            _hasUnreadCache[userId] = hasUnread;
            return hasUnread;
        }

        public async Task NotifyMessageSentAsync(Message message, CancellationToken cancellationToken = default) {
            if (message == null || string.IsNullOrEmpty(message.SenderId) || message.IsDeleted) {
                return;
            }

            var now = DateTime.UtcNow;

            var senderMember = await _context.ConversationMembers
                .FirstOrDefaultAsync(
                    cm => cm.ConversationId == message.ConversationId && cm.UserId == message.SenderId,
                    cancellationToken);
            if (senderMember != null) {
                senderMember.LastReadAt = now;
            }

            string? parentSenderId = null;
            if (message.ParentMessageId.HasValue) {
                parentSenderId = await _context.Messages
                    .AsNoTracking()
                    .Where(m => m.Id == message.ParentMessageId.Value && m.ConversationId == message.ConversationId)
                    .Select(m => m.SenderId)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            var recipients = await _context.ConversationMembers
                .AsNoTracking()
                .Where(cm => cm.ConversationId == message.ConversationId && cm.UserId != message.SenderId)
                .Join(
                    _context.Users.AsNoTracking(),
                    cm => cm.UserId,
                    u => u.Id,
                    (_, u) => new { u.Id, u.IsWithdrawn, u.NotifyMessages })
                .Where(u => !u.IsWithdrawn && u.NotifyMessages)
                .ToListAsync(cancellationToken);

            var recipientIds = new List<string>();
            foreach (var recipient in recipients.DistinctBy(r => r.Id)) {
                var type = (!string.IsNullOrEmpty(parentSenderId) && recipient.Id == parentSenderId)
                    ? NotificationType.MessageReply
                    : NotificationType.NewMessage;

                _context.Notifications.Add(new Notification {
                    RecipientUserId = recipient.Id,
                    ActorUserId = message.SenderId,
                    Type = type,
                    ConversationId = message.ConversationId,
                    MessageId = message.Id,
                    IsRead = false,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                recipientIds.Add(recipient.Id);
                _hasUnreadCache.Remove(recipient.Id);
            }

            if (senderMember != null || recipientIds.Count > 0) {
                await _context.SaveChangesAsync(cancellationToken);
            }

            foreach (var recipientId in recipientIds) {
                await PruneOldNotificationsAsync(recipientId, cancellationToken);
            }
        }

        public async Task NotifyCommentCreatedAsync(Comment comment, CancellationToken cancellationToken = default) {
            if (comment == null || string.IsNullOrEmpty(comment.UserId) || comment.IsDeleted) {
                return;
            }

            var recipientTypes = new Dictionary<string, NotificationType>(StringComparer.Ordinal);
            long? postId = comment.DocId;

            if (comment.ParentId.HasValue) {
                var parentInfo = await _context.Comments
                    .AsNoTracking()
                    .Where(c => c.Id == comment.ParentId.Value)
                    .Select(c => new { c.UserId, c.DocId })
                    .FirstOrDefaultAsync(cancellationToken);

                if (parentInfo != null) {
                    postId ??= parentInfo.DocId;
                    if (!string.IsNullOrEmpty(parentInfo.UserId) && parentInfo.UserId != comment.UserId) {
                        recipientTypes[parentInfo.UserId] = NotificationType.CommentReply;
                    }
                }
            }

            if (postId.HasValue) {
                var postAuthorId = await _context.Posts
                    .AsNoTracking()
                    .Where(p => p.Id == postId.Value)
                    .Select(p => p.UserId)
                    .FirstOrDefaultAsync(cancellationToken);

                if (!string.IsNullOrEmpty(postAuthorId)
                    && postAuthorId != comment.UserId
                    && !recipientTypes.ContainsKey(postAuthorId)) {
                    recipientTypes[postAuthorId] = NotificationType.PostComment;
                }
            }

            if (recipientTypes.Count == 0) {
                return;
            }

            var candidateIds = recipientTypes.Keys.ToList();
            var eligibleIds = await _context.Users
                .AsNoTracking()
                .Where(u => candidateIds.Contains(u.Id) && !u.IsWithdrawn && u.NotifyReplies)
                .Select(u => u.Id)
                .ToListAsync(cancellationToken);

            if (eligibleIds.Count == 0) {
                return;
            }

            var now = DateTime.UtcNow;
            foreach (var recipientId in eligibleIds) {
                _context.Notifications.Add(new Notification {
                    RecipientUserId = recipientId,
                    ActorUserId = comment.UserId,
                    Type = recipientTypes[recipientId],
                    PostId = postId,
                    CommentId = comment.Id,
                    IsRead = false,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                _hasUnreadCache.Remove(recipientId);
            }

            await _context.SaveChangesAsync(cancellationToken);

            foreach (var recipientId in eligibleIds) {
                await PruneOldNotificationsAsync(recipientId, cancellationToken);
            }
        }

        public async Task NotifyReactionToggledAsync(
            string actorUserId,
            string targetType,
            long targetId,
            ReactionType reactionType,
            bool isAdded,
            CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(actorUserId)) {
                return;
            }

            string? recipientUserId = null;
            NotificationType notifType;
            long? postId = null;
            long? commentId = null;
            long? conversationId = null;
            long? messageId = null;

            if (targetType == "Post") {
                var post = await _context.Posts
                    .AsNoTracking()
                    .Where(p => p.Id == targetId)
                    .Select(p => new { p.Id, p.UserId })
                    .FirstOrDefaultAsync(cancellationToken);
                if (post == null) return;
                recipientUserId = post.UserId;
                postId = post.Id;
                notifType = NotificationType.PostReaction;
            } else if (targetType == "Comment") {
                var comment = await _context.Comments
                    .AsNoTracking()
                    .Where(c => c.Id == targetId && !c.IsDeleted)
                    .Select(c => new { c.Id, c.UserId, c.DocId })
                    .FirstOrDefaultAsync(cancellationToken);
                if (comment == null) return;
                recipientUserId = comment.UserId;
                commentId = comment.Id;
                postId = comment.DocId;
                notifType = NotificationType.CommentReaction;
            } else if (targetType == "Message") {
                var message = await _context.Messages
                    .AsNoTracking()
                    .Where(m => m.Id == targetId && !m.IsDeleted)
                    .Select(m => new { m.Id, m.SenderId, m.ConversationId })
                    .FirstOrDefaultAsync(cancellationToken);
                if (message == null) return;
                recipientUserId = message.SenderId;
                messageId = message.Id;
                conversationId = message.ConversationId;
                notifType = NotificationType.MessageReaction;
            } else {
                return;
            }

            if (string.IsNullOrEmpty(recipientUserId) || recipientUserId == actorUserId) {
                return;
            }

            var matchingQuery = _context.Notifications.Where(n =>
                n.RecipientUserId == recipientUserId
                && n.ActorUserId == actorUserId
                && n.Type == notifType
                && n.ReactionType == reactionType
                && n.PostId == postId
                && n.CommentId == commentId
                && n.MessageId == messageId);

            if (!isAdded) {
                var unreadMatches = await matchingQuery
                    .Where(n => !n.IsRead)
                    .ToListAsync(cancellationToken);
                if (unreadMatches.Count > 0) {
                    _context.Notifications.RemoveRange(unreadMatches);
                    _hasUnreadCache.Remove(recipientUserId);
                    await _context.SaveChangesAsync(cancellationToken);
                }
                return;
            }

            var recipientAllowed = await _context.Users
                .AsNoTracking()
                .AnyAsync(u => u.Id == recipientUserId && !u.IsWithdrawn && u.NotifyReactions, cancellationToken);
            if (!recipientAllowed) {
                return;
            }

            var alreadyExists = await matchingQuery.AnyAsync(cancellationToken);
            if (alreadyExists) {
                return;
            }

            var now = DateTime.UtcNow;
            _context.Notifications.Add(new Notification {
                RecipientUserId = recipientUserId,
                ActorUserId = actorUserId,
                Type = notifType,
                PostId = postId,
                CommentId = commentId,
                ConversationId = conversationId,
                MessageId = messageId,
                ReactionType = reactionType,
                IsRead = false,
                CreatedAt = now,
                UpdatedAt = now
            });
            _hasUnreadCache.Remove(recipientUserId);

            await _context.SaveChangesAsync(cancellationToken);
            await PruneOldNotificationsAsync(recipientUserId, cancellationToken);
        }

        public async Task HandleCommentDeletedAsync(long commentId, CancellationToken cancellationToken = default) {
            var unread = await _context.Notifications
                .Where(n => n.CommentId == commentId && !n.IsRead)
                .ToListAsync(cancellationToken);
            if (unread.Count == 0) {
                return;
            }

            foreach (var n in unread) {
                _hasUnreadCache.Remove(n.RecipientUserId);
            }
            _context.Notifications.RemoveRange(unread);
            await _context.SaveChangesAsync(cancellationToken);
        }

        public async Task HandleMessageDeletedAsync(long messageId, CancellationToken cancellationToken = default) {
            var unread = await _context.Notifications
                .Where(n => n.MessageId == messageId && !n.IsRead)
                .ToListAsync(cancellationToken);
            if (unread.Count == 0) {
                return;
            }

            foreach (var n in unread) {
                _hasUnreadCache.Remove(n.RecipientUserId);
            }
            _context.Notifications.RemoveRange(unread);
            await _context.SaveChangesAsync(cancellationToken);
        }

        public async Task<string?> MarkReadAndResolveTargetUrlAsync(
            long notificationId,
            string userId,
            bool isAdmin = false,
            CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(userId)) {
                return null;
            }

            var notification = await _context.Notifications
                .FirstOrDefaultAsync(n => n.Id == notificationId && n.RecipientUserId == userId, cancellationToken);
            if (notification == null) {
                return null;
            }

            if (!notification.IsRead) {
                notification.IsRead = true;
                notification.ReadAt = DateTime.UtcNow;
                _hasUnreadCache.Remove(userId);
                await _context.SaveChangesAsync(cancellationToken);
            }

            switch (notification.Type) {
                case NotificationType.NewMessage:
                case NotificationType.MessageReply:
                case NotificationType.MessageReaction: {
                    if (!notification.ConversationId.HasValue) {
                        return null;
                    }
                    var convId = notification.ConversationId.Value;
                    var isMember = await _context.ConversationMembers
                        .AsNoTracking()
                        .AnyAsync(cm => cm.ConversationId == convId && cm.UserId == userId, cancellationToken);
                    if (!isMember) {
                        return null;
                    }

                    if (notification.MessageId.HasValue) {
                        var msgExists = await _context.Messages
                            .AsNoTracking()
                            .AnyAsync(m => m.Id == notification.MessageId.Value && m.ConversationId == convId, cancellationToken);
                        if (msgExists) {
                            return $"/Message/Details/{convId}?messageId={notification.MessageId.Value}#message-{notification.MessageId.Value}";
                        }
                    }

                    return $"/Message/Details/{convId}";
                }

                case NotificationType.PostComment:
                case NotificationType.CommentReply:
                case NotificationType.PostReaction:
                case NotificationType.CommentReaction: {
                    if (!notification.PostId.HasValue) {
                        return null;
                    }
                    var postId = notification.PostId.Value;
                    var post = await _context.Posts
                        .AsNoTracking()
                        .Where(p => p.Id == postId)
                        .Select(p => new { p.Id, p.UserId, p.IsSexual, p.IsViolence })
                        .FirstOrDefaultAsync(cancellationToken);
                    if (post == null) {
                        return null;
                    }

                    var isAuthorOrAdmin = post.UserId == userId || isAdmin;
                    if (!isAuthorOrAdmin && (post.IsSexual || post.IsViolence)) {
                        var user = await _context.Users
                            .AsNoTracking()
                            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
                        var isAdult = user?.IsAdult() == true;
                        var canViewSexual = isAdult && user!.ShowSexual;
                        var canViewViolence = isAdult && user!.ShowViolence;
                        if ((post.IsSexual && !canViewSexual) || (post.IsViolence && !canViewViolence)) {
                            return null;
                        }
                    }

                    if (notification.CommentId.HasValue) {
                        var commentExists = await _context.Comments
                            .AsNoTracking()
                            .AnyAsync(c => c.Id == notification.CommentId.Value && c.DocId == postId, cancellationToken);
                        if (commentExists) {
                            return $"/Post/Details/{postId}#comment-{notification.CommentId.Value}";
                        }
                    }

                    return $"/Post/Details/{postId}";
                }

                default:
                    return null;
            }
        }

        public async Task<int> MarkAllReadAsync(string userId, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(userId)) {
                return 0;
            }

            var unreadList = await _context.Notifications
                .Where(n => n.RecipientUserId == userId && !n.IsRead)
                .ToListAsync(cancellationToken);
            if (unreadList.Count == 0) {
                _hasUnreadCache[userId] = false;
                return 0;
            }

            var now = DateTime.UtcNow;
            foreach (var n in unreadList) {
                n.IsRead = true;
                n.ReadAt = now;
            }

            _hasUnreadCache[userId] = false;
            await _context.SaveChangesAsync(cancellationToken);
            return unreadList.Count;
        }

        public async Task MarkConversationReadAsync(string userId, long conversationId, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(userId)) {
                return;
            }

            var now = DateTime.UtcNow;
            var changed = false;

            var member = await _context.ConversationMembers
                .FirstOrDefaultAsync(cm => cm.ConversationId == conversationId && cm.UserId == userId, cancellationToken);
            if (member != null) {
                member.LastReadAt = now;
                changed = true;
            }

            var unreadList = await _context.Notifications
                .Where(n => n.RecipientUserId == userId && n.ConversationId == conversationId && !n.IsRead)
                .ToListAsync(cancellationToken);
            if (unreadList.Count > 0) {
                foreach (var n in unreadList) {
                    n.IsRead = true;
                    n.ReadAt = now;
                }
                _hasUnreadCache.Remove(userId);
                changed = true;
            }

            if (changed) {
                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        public async Task MarkPostReadAsync(string userId, long postId, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(userId)) {
                return;
            }

            var unreadList = await _context.Notifications
                .Where(n => n.RecipientUserId == userId && n.PostId == postId && !n.IsRead)
                .ToListAsync(cancellationToken);
            if (unreadList.Count == 0) {
                return;
            }

            var now = DateTime.UtcNow;
            foreach (var n in unreadList) {
                n.IsRead = true;
                n.ReadAt = now;
            }

            _hasUnreadCache.Remove(userId);
            await _context.SaveChangesAsync(cancellationToken);
        }

        public async Task PruneOldNotificationsAsync(string recipientUserId, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(recipientUserId)) {
                return;
            }
            var cutoff = DateTime.UtcNow.AddDays(-ReadRetentionDays);

            var expiredRead = await _context.Notifications
                .Where(n => n.RecipientUserId == recipientUserId && n.IsRead && n.CreatedAt < cutoff)
                .ToListAsync(cancellationToken);

            var overflow = await _context.Notifications
                .Where(n => n.RecipientUserId == recipientUserId)
                .OrderByDescending(n => n.CreatedAt)
                .ThenByDescending(n => n.Id)
                .Skip(MaxNotificationsPerUser)
                .ToListAsync(cancellationToken);

            if (expiredRead.Count == 0 && overflow.Count == 0) {
                return;
            }

            var toRemove = expiredRead
                .Concat(overflow)
                .DistinctBy(n => n.Id)
                .ToList();

            if (toRemove.Count > 0) {
                _context.Notifications.RemoveRange(toRemove);
                _hasUnreadCache.Remove(recipientUserId);
                await _context.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
