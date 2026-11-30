using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CollectionMaxxing.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BoxSourceServer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_scan_candidates_box_source",
                table: "scan_candidates");

            migrationBuilder.AddCheckConstraint(
                name: "ck_scan_candidates_box_source",
                table: "scan_candidates",
                sql: "\"box_source\" in ('ocr', 'rect', 'server')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A reader's own box has no place under the older rule: the box stays, its source is forgotten.
            migrationBuilder.Sql("update scan_candidates set box_source = null where box_source = 'server';");

            migrationBuilder.DropCheckConstraint(
                name: "ck_scan_candidates_box_source",
                table: "scan_candidates");

            migrationBuilder.AddCheckConstraint(
                name: "ck_scan_candidates_box_source",
                table: "scan_candidates",
                sql: "\"box_source\" in ('ocr', 'rect')");
        }
    }
}
