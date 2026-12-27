using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Meguri.Models;
using Meguri.ViewModels.Shared;

namespace Meguri.ViewModels.Moderation {
    public class ReportCreateViewModel {
        public ModerationTargetType TargetType { get; set; }

        [Required(ErrorMessage = "Validation_Required")]
        [MaxLength(128)]
        public string TargetId { get; set; } = string.Empty;

        public string TargetSummary { get; set; } = string.Empty;

        public string TargetUrl { get; set; } = string.Empty;

        public string? ReturnUrl { get; set; }

        [Display(Name = "Report_ReasonLabel")]
        public ModerationReportReason Reason { get; set; } = ModerationReportReason.Spam;

        [Display(Name = "Report_DetailsLabel")]
        [StringLength(500, ErrorMessage = "Validation_StringLengthMax")]
        public string? Details { get; set; }
    }

    public class ModerationIndexViewModel {
        public string Filter { get; set; } = "open";
        public int OpenCount { get; set; }
        public List<ModerationReport> Reports { get; set; } = new List<ModerationReport>();
        public PaginationViewModel Pagination { get; set; } = new PaginationViewModel();
    }
}
