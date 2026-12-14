using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ContainerAppScripts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RunAppScripts",
                table: "RunbookWaves",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RunAppScripts",
                table: "RunbookRunWaves",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "UpdateRecipeAvailable",
                table: "Containers",
                type: "TEXT",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdateRecipeCheckedAt",
                table: "Containers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UpdateRecipeError",
                table: "Containers",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UpdateRecipeVersion",
                table: "Containers",
                type: "TEXT",
                maxLength: 60,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RunAppScripts",
                table: "RunbookWaves");

            migrationBuilder.DropColumn(
                name: "RunAppScripts",
                table: "RunbookRunWaves");

            migrationBuilder.DropColumn(
                name: "UpdateRecipeAvailable",
                table: "Containers");

            migrationBuilder.DropColumn(
                name: "UpdateRecipeCheckedAt",
                table: "Containers");

            migrationBuilder.DropColumn(
                name: "UpdateRecipeError",
                table: "Containers");

            migrationBuilder.DropColumn(
                name: "UpdateRecipeVersion",
                table: "Containers");
        }
    }
}
