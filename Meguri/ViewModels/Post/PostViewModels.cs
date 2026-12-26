using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Meguri.Models;
using Meguri.ViewModels.Shared;

namespace Meguri.ViewModels.Post {
    public class PostTagInputViewModel {
        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("conceptId")]
        public long? ConceptId { get; set; }

        [JsonPropertyName("createNewConcept")]
        public bool CreateNewConcept { get; set; }

        [JsonPropertyName("description")]
        [MaxLength(200)]
        public string? Description { get; set; }

        [JsonPropertyName("hint")]
        public string? Hint { get; set; }
    }

    public class PostIndexViewModel {
        public List<Meguri.Models.Post> Posts { get; set; } = new List<Meguri.Models.Post>();
        public List<Meguri.Models.Fandom> Fandoms { get; set; } = new List<Meguri.Models.Fandom>();
        public Meguri.Models.Fandom? CurrentFandom { get; set; }
        public string? CurrentTag { get; set; }
        public string? CurrentSearch { get; set; }
        public bool CanPostToCurrentFandom { get; set; }
        public PaginationViewModel Pagination { get; set; } = new PaginationViewModel();
    }

    public class PostDetailsViewModel {
        public Meguri.Models.Post Post { get; set; } = null!;
        public string DisplayTitle { get; set; } = string.Empty;
        public string RenderedBodyHtml { get; set; } = string.Empty;
        public bool IsAuthor { get; set; }
        public List<Meguri.Models.Fandom> Ancestors { get; set; } = new List<Meguri.Models.Fandom>();
        public HashSet<long> HomographConceptIds { get; set; } = new HashSet<long>();
    }

    public class MarkdownPreviewRequest {
        public string? Markdown { get; set; }
    }

    public class MarkdownEditorViewModel {
        public string InputId { get; set; } = "Text";
        public string InputName { get; set; } = "Text";
        public string? Value { get; set; }
        public string? Placeholder { get; set; }
        public string? AriaLabel { get; set; }
        public int Rows { get; set; } = 10;
        public int? MaxLength { get; set; }
        public bool Required { get; set; } = false;
        public string ToggleInputId { get; set; } = "UseMarkdown";
        public string ToggleInputName { get; set; } = "UseMarkdown";
        public bool UseMarkdown { get; set; } = false;
    }

    public class PostCreateViewModel {
        [Display(Name = "Post_PostName")]
        [StringLength(200, ErrorMessage = "Validation_StringLengthMax")]
        public string? Name { get; set; }

        [Display(Name = "Post_PostText")]
        public string? Text { get; set; }

        [Display(Name = "Post_UseMarkdown")]
        public bool UseMarkdown { get; set; } = false;

        [Required(ErrorMessage = "Validation_Required")]
        [Display(Name = "Post_SelectFandom")]
        public int FandomId { get; set; }

        [Display(Name = "Post_NSFW_Sexual")]
        public bool IsSexual { get; set; } = false;

        [Display(Name = "Post_NSFW_Violence")]
        public bool IsViolence { get; set; } = false;

        [Display(Name = "Post_Public")]
        public bool IsPublic { get; set; } = false;

        [Display(Name = "Post_AttachImages")]
        public List<IFormFile>? ImageFiles { get; set; } = new List<IFormFile>();

        [Display(Name = "Post_Tags")]
        public List<string> Tags { get; set; } = new List<string>();

        public List<PostTagInputViewModel> TagItems { get; set; } = new List<PostTagInputViewModel>();

        public List<PostTagInputViewModel> GetInitialTagItems() {
            if (TagItems != null && TagItems.Count > 0) {
                return TagItems;
            }
            return (Tags ?? new List<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => new PostTagInputViewModel { Text = t })
                .ToList();
        }
    }

    public class PostEditViewModel {
        public long Id { get; set; }

        [Display(Name = "Post_PostName")]
        [StringLength(200, ErrorMessage = "Validation_StringLengthMax")]
        public string? Name { get; set; }

        [Display(Name = "Post_PostText")]
        public string? Text { get; set; }

        [Display(Name = "Post_UseMarkdown")]
        public bool UseMarkdown { get; set; } = false;

        [Required(ErrorMessage = "Validation_Required")]
        [Display(Name = "Post_SelectFandom")]
        public int FandomId { get; set; }

        [Display(Name = "Post_NSFW_Sexual")]
        public bool IsSexual { get; set; } = false;

        [Display(Name = "Post_NSFW_Violence")]
        public bool IsViolence { get; set; } = false;

        [Display(Name = "Post_Public")]
        public bool IsPublic { get; set; } = false;

        [Display(Name = "Post_Pinned")]
        public bool IsPinned { get; set; } = false;

        [Display(Name = "Post_Locked")]
        public bool IsLocked { get; set; } = false;

        [Display(Name = "Post_Tags")]
        public List<string> Tags { get; set; } = new List<string>();

        public List<PostTagInputViewModel> TagItems { get; set; } = new List<PostTagInputViewModel>();

        public List<PostTagInputViewModel> GetInitialTagItems() {
            if (TagItems != null && TagItems.Count > 0) {
                return TagItems;
            }
            return (Tags ?? new List<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => new PostTagInputViewModel { Text = t })
                .ToList();
        }

        // 既存の添付画像と表示順序
        public List<PostImageItemViewModel> ExistingImages { get; set; } = new List<PostImageItemViewModel>();

        // 新規追加する画像
        [Display(Name = "Post_AttachImages")]
        public List<IFormFile>? NewImageFiles { get; set; } = new List<IFormFile>();
    }

    public class PostImageItemViewModel {
        public long ImageId { get; set; }
        public string ImageName { get; set; } = string.Empty;
        public int DisplayOrder { get; set; }
        public bool Remove { get; set; } = false;
    }
}
