using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Meguri.Models {

    [Table("FandomTranslations")]
    [Index(nameof(FandomId), nameof(Culture), IsUnique = true)]
    [Index(nameof(Culture), nameof(Name))]
    public class FandomTranslation {
        public int Id { get; set; }

        public int FandomId { get; set; }

        [ForeignKey(nameof(FandomId))]
        public Fandom Fandom { get; set; } = null!;

        [Required]
        [MaxLength(10)]
        public string Culture { get; set; } = string.Empty;

        [Required(ErrorMessage = "Validation_Required")]
        [MaxLength(100)]
        public string Name { get; set; } = string.Empty;
    }
}
