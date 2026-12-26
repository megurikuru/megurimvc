using System.Threading;
using System.Threading.Tasks;
using Meguri.Models;

namespace Meguri.Services {
    public interface INotificationService {
        Task<bool> HasUnreadAsync(string? userId, CancellationToken cancellationToken = default);

        Task NotifyMessageSentAsync(Message message, CancellationToken cancellationToken = default);

        Task NotifyCommentCreatedAsync(Comment comment, CancellationToken cancellationToken = default);

        Task NotifyReactionToggledAsync(
            string actorUserId,
            string targetType,
            long targetId,
            ReactionType reactionType,
            bool isAdded,
            CancellationToken cancellationToken = default);

        Task HandleCommentDeletedAsync(long commentId, CancellationToken cancellationToken = default);

        Task HandleMessageDeletedAsync(long messageId, CancellationToken cancellationToken = default);

        Task<string?> MarkReadAndResolveTargetUrlAsync(long notificationId, string userId, bool isAdmin = false, CancellationToken cancellationToken = default);

        Task<int> MarkAllReadAsync(string userId, CancellationToken cancellationToken = default);

        Task MarkConversationReadAsync(string userId, long conversationId, CancellationToken cancellationToken = default);

        Task MarkPostReadAsync(string userId, long postId, CancellationToken cancellationToken = default);

        Task PruneOldNotificationsAsync(string userId, CancellationToken cancellationToken = default);
    }
}
