using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Smartnet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase10ChequeRealization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "cheque_status",
                table: "cheques",
                type: "varchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Issued")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<DateOnly>(
                name: "realized_on",
                table: "cheques",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cheque_status",
                table: "cheques");

            migrationBuilder.DropColumn(
                name: "realized_on",
                table: "cheques");
        }
    }
}
