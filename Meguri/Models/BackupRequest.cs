using System;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Models {
    public enum BackupRequestStatus {
        Pending = 0,
        Processing = 1,
        Completed = 2,
        Failed = 3,
        Expired = 4,
        Cancelled = 5
    }

    [Table("BackupRequests")]
    [Index(nameof(UserId), nameof(RequestedAt))]
    [Index(nameof(Status), nameof(RequestedAt))]
    public class BackupRequest {
        public Guid Id { get; set; } = Guid.NewGuid();

        public string UserId { get; set; } = string.Empty;
        public ApplicationUser? User { get; set; }

        public BackupRequestStatus Status { get; set; } = BackupRequestStatus.Pending;

        public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public DateTime? ExpiresAt { get; set; }

        public string? ArchiveStorageKey { get; set; }
        public long? ArchiveSizeBytes { get; set; }

        public int PostCount { get; set; }
        public int CommentCount { get; set; }
        public int MessageCount { get; set; }
        public int ImageCount { get; set; }

        public bool IsTruncated { get; set; }
        public int ExcludedPostCount { get; set; }
        public int ExcludedCommentCount { get; set; }
        public int ExcludedMessageCount { get; set; }
        public int ExcludedImageCount { get; set; }
        public DateTime? OldestIncludedAt { get; set; }

        public int AttemptCount { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTime? EmailNotifiedAt { get; set; }
    }
}
