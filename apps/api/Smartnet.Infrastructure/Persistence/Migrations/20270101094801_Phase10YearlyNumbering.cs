using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Smartnet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase10YearlyNumbering : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "yearly_from",
                table: "document_series",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "document_series_years",
                columns: table => new
                {
                    series_id = table.Column<long>(type: "bigint", nullable: false),
                    year = table.Column<int>(type: "int", nullable: false),
                    next_number = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_series_years", x => new { x.series_id, x.year });
                    table.ForeignKey(
                        name: "FK_document_series_years_document_series_series_id",
                        column: x => x.series_id,
                        principalTable: "document_series",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "document_series_years");

            migrationBuilder.DropColumn(
                name: "yearly_from",
                table: "document_series");
        }
    }
}
