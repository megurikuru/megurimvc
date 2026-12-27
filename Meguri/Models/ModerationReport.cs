using System;
using System.ComponentModel.DataAnnotations;

namespace Meguri.Models {
    public enum ModerationTargetType {
        Post = 0,
        Comment = 1,
        User = 2
    }

    public enum ModerationReportReason {
        Spam = 0,
        ZoningViolation = 1,
        IllegalOrRights = 2,
        Harassment = 3,
        Other = 4
    }

    public enum ModerationReportStatus {
        Open = 0,
        Resolved = 1,
        Dismissed = 2
    }

    public class ModerationReport {
        public long Id { get; set; }

        public ModerationTargetType TargetType { get; set; }

        [Required]
        [MaxLength(128)]
        public string TargetId { get; set; } = string.Empty;

        [Required]
        [MaxLength(512)]
        public string TargetUrl { get; set; } = string.Empty;

        [MaxLength(200)]
        public string TargetSummary { get; set; } = string.Empty;

        public string? TargetUserId { get; set; }
        public ApplicationUser? TargetUser { get; set; }

        public string? ReporterUserId { get; set; }
        public ApplicationUser? ReporterUser { get; set; }

        public ModerationReportReason Reason { get; set; }

        [MaxLength(500)]
        public string Details { get; set; } = string.Empty;

        public ModerationReportStatus Status { get; set; } = ModerationReportStatus.Open;

        public string? ResolvedByUserId { get; set; }
        public ApplicationUser? ResolvedByUser { get; set; }

        public DateTime? ResolvedAt { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
