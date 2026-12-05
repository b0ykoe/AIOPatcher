using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReleasePreview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PreviewAt",
                table: "ReleaseReadiness",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviewJson",
                table: "ReleaseReadiness",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReleasePreviewRequestedAt",
                table: "Hosts",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreviewAt",
                table: "ReleaseReadiness");

            migrationBuilder.DropColumn(
                name: "PreviewJson",
                table: "ReleaseReadiness");

            migrationBuilder.DropColumn(
                name: "ReleasePreviewRequestedAt",
                table: "Hosts");
        }
    }
}
