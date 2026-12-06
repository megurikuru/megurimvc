using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;

namespace Meguri.ViewModels.Manage {
    public class IndexViewModel {
        [Required(ErrorMessage = "Validation_Required")]
        [StringLength(256, ErrorMessage = "Validation_StringLengthMax")]
        [Display(Name = "Manage_Profile_Username")]
        public string Username { get; set; }

        public bool IsEmailConfirmed { get; set; }

        [Required(ErrorMessage = "Validation_Required")]
        [EmailAddress(ErrorMessage = "Validation_InvalidEmail")]
        [Display(Name = "Manage_Profile_Email")]
        public string Email { get; set; }

        [Phone(ErrorMessage = "Validation_InvalidPhone")]
        [Display(Name = "Manage_Profile_PhoneNumber")]
        public string? PhoneNumber { get; set; }

        [Display(Name = "Manage_Profile_DateOfBirth")]
        [DataType(DataType.Date)]
        public DateOnly DateOfBirth { get; set; }

        [Display(Name = "Manage_Profile_Bio")]
        [StringLength(1000, ErrorMessage = "Validation_StringLengthMax")]
        public string? Bio { get; set; } = string.Empty;

        [Display(Name = "Post_UseMarkdown")]
        public bool UseMarkdownBio { get; set; } = false;

        public bool IsProfilePublic { get; set; }

        public Microsoft.AspNetCore.Http.IFormFile? AvatarFile { get; set; }
        public Microsoft.AspNetCore.Http.IFormFile? HeaderFile { get; set; }
        public bool RemoveAvatar { get; set; }
        public bool RemoveHeader { get; set; }

        public long? AvatarImageId { get; set; }
        public long? HeaderImageId { get; set; }

        public List<string?> ExternalUrls { get; set; } = new() { null, null, null, null, null };

        public string? StatusMessage { get; set; }
    }
}
