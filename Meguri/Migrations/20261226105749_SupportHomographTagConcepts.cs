using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Meguri.Migrations
{
    /// <inheritdoc />
    public partial class SupportHomographTagConcepts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tags_NormalizedText",
                schema: "public",
                table: "Tags");

            migrationBuilder.DropIndex(
                name: "IX_Tags_TagConceptId",
                schema: "public",
                table: "Tags");

            migrationBuilder.AddColumn<string>(
                name: "Description",
                schema: "public",
                table: "TagConcepts",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tags_NormalizedText",
                schema: "public",
                table: "Tags",
                column: "NormalizedText");

            migrationBuilder.CreateIndex(
                name: "IX_Tags_TagConceptId_NormalizedText",
                schema: "public",
                table: "Tags",
                columns: new[] { "TagConceptId", "NormalizedText" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tags_NormalizedText",
                schema: "public",
                table: "Tags");

            migrationBuilder.DropIndex(
                name: "IX_Tags_TagConceptId_NormalizedText",
                schema: "public",
                table: "Tags");

            migrationBuilder.DropColumn(
                name: "Description",
                schema: "public",
                table: "TagConcepts");

            migrationBuilder.CreateIndex(
                name: "IX_Tags_NormalizedText",
                schema: "public",
                table: "Tags",
                column: "NormalizedText",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tags_TagConceptId",
                schema: "public",
                table: "Tags",
                column: "TagConceptId");
        }
    }
}
