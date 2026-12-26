using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Meguri.Models {
    [Table("Notifications")]
    public class Notification {
        public long Id { get; set; }

        [Required]
        public string RecipientUserId { get; set; } = string.Empty;
        public ApplicationUser? RecipientUser { get; set; }

        public string? ActorUserId { get; set; }
        public ApplicationUser? ActorUser { get; set; }

        public NotificationType Type { get; set; }

        public long? PostId { get; set; }
        public Post? Post { get; set; }

        public long? CommentId { get; set; }
        public Comment? Comment { get; set; }

        public long? ConversationId { get; set; }
        public Conversation? Conversation { get; set; }

        public long? MessageId { get; set; }
        public Message? Message { get; set; }

        public ReactionType? ReactionType { get; set; }

        public bool IsRead { get; set; } = false;
        public DateTime? ReadAt { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
