using System;
using System.Collections.Generic;
using Meguri.Models;
using Meguri.ViewModels.Shared;

namespace Meguri.ViewModels.Manage {
    public class NotificationsViewModel {
        public List<NotificationItemViewModel> Notifications { get; set; } = new();
        public bool UnreadOnly { get; set; }
        public int UnreadCount { get; set; }
        public PaginationViewModel Pagination { get; set; } = null!;
        public string? StatusMessage { get; set; }
    }

    public class NotificationItemViewModel {
        public long Id { get; set; }
        public NotificationType Type { get; set; }
        public ReactionType? ReactionType { get; set; }
        public bool IsRead { get; set; }
        public DateTime CreatedAt { get; set; }
        public string ActorDisplayName { get; set; } = string.Empty;
        public long? ActorAvatarImageId { get; set; }
        public string SummaryText { get; set; } = string.Empty;
        public string? PreviewText { get; set; }
        public bool IsTargetAvailable { get; set; }
    }
}
