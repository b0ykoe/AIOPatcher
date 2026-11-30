using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Cvss : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "MaxCvss",
                table: "PendingUpdates",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "Cvss",
                table: "CveInfos",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxCvss",
                table: "PendingUpdates");

            migrationBuilder.DropColumn(
                name: "Cvss",
                table: "CveInfos");
        }
    }
}
