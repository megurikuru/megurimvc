using System.ComponentModel.DataAnnotations;

namespace Meguri.ViewModels.Comment {
    public class EditCommentViewModel {
        public long Id { get; set; }

        public string? ReturnUrl { get; set; }

        [Required(ErrorMessage = "Validation_Required")]
        [Display(Name = "Comment_Header")]
        public string Text { get; set; } = string.Empty;

        [Display(Name = "Post_UseMarkdown")]
        public bool UseMarkdown { get; set; } = false;
    }
}
