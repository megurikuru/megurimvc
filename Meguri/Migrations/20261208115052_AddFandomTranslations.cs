using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Meguri.Migrations
{
    /// <inheritdoc />
    public partial class AddFandomTranslations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FandomTranslations",
                schema: "public",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FandomId = table.Column<int>(type: "integer", nullable: false),
                    Culture = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FandomTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FandomTranslations_Fandoms_FandomId",
                        column: x => x.FandomId,
                        principalSchema: "public",
                        principalTable: "Fandoms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FandomTranslations_Culture_Name",
                schema: "public",
                table: "FandomTranslations",
                columns: new[] { "Culture", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_FandomTranslations_FandomId_Culture",
                schema: "public",
                table: "FandomTranslations",
                columns: new[] { "FandomId", "Culture" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FandomTranslations",
                schema: "public");
        }
    }
}
