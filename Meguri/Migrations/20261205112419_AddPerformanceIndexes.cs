using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Meguri.Migrations
{
    /// <inheritdoc />
    public partial class AddPerformanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Posts_FandomId_UpdatedAt",
                schema: "public",
                table: "Posts",
                columns: new[] { "FandomId", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Posts_IsPublic_IsSexual_IsViolence_UpdatedAt",
                schema: "public",
                table: "Posts",
                columns: new[] { "IsPublic", "IsSexual", "IsViolence", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Posts_UserId_CreatedAt",
                schema: "public",
                table: "Posts",
                columns: new[] { "UserId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Posts_FandomId_UpdatedAt",
                schema: "public",
                table: "Posts");

            migrationBuilder.DropIndex(
                name: "IX_Posts_IsPublic_IsSexual_IsViolence_UpdatedAt",
                schema: "public",
                table: "Posts");

            migrationBuilder.DropIndex(
                name: "IX_Posts_UserId_CreatedAt",
                schema: "public",
                table: "Posts");
        }
    }
}
