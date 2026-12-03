using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Meguri.Migrations
{
    /// <inheritdoc />
    public partial class AddTagIdToPostTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PostTags_PostId_TagConceptId",
                schema: "public",
                table: "PostTags");

            migrationBuilder.AddColumn<long>(
                name: "TagId",
                schema: "public",
                table: "PostTags",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.Sql(@"
                UPDATE public.""PostTags"" pt
                SET ""TagId"" = (
                    SELECT t.""Id""
                    FROM public.""Tags"" t
                    WHERE t.""TagConceptId"" = pt.""TagConceptId""
                    ORDER BY t.""IsCanonical"" DESC, t.""Id"" ASC
                    LIMIT 1
                )
                WHERE pt.""TagId"" = 0;

                DELETE FROM public.""PostTags""
                WHERE ""TagId"" = 0 OR ""TagId"" IS NULL;
            ");

            migrationBuilder.CreateIndex(
                name: "IX_PostTags_PostId_TagId",
                schema: "public",
                table: "PostTags",
                columns: new[] { "PostId", "TagId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PostTags_TagId",
                schema: "public",
                table: "PostTags",
                column: "TagId");

            migrationBuilder.AddForeignKey(
                name: "FK_PostTags_Tags_TagId",
                schema: "public",
                table: "PostTags",
                column: "TagId",
                principalSchema: "public",
                principalTable: "Tags",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PostTags_Tags_TagId",
                schema: "public",
                table: "PostTags");

            migrationBuilder.DropIndex(
                name: "IX_PostTags_PostId_TagId",
                schema: "public",
                table: "PostTags");

            migrationBuilder.DropIndex(
                name: "IX_PostTags_TagId",
                schema: "public",
                table: "PostTags");

            migrationBuilder.DropColumn(
                name: "TagId",
                schema: "public",
                table: "PostTags");

            migrationBuilder.CreateIndex(
                name: "IX_PostTags_PostId_TagConceptId",
                schema: "public",
                table: "PostTags",
                columns: new[] { "PostId", "TagConceptId" },
                unique: true);
        }
    }
}
