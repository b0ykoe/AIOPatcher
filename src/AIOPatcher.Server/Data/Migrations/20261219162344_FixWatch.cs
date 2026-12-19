using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class FixWatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Wer "Aktiv ausgenutzte Lücke (KEV)" (128) bekommt, soll auch erfahren, wenn es dafür endlich ein Update gibt (262144)
            migrationBuilder.Sql("""UPDATE "NotificationChannels" SET "Events" = "Events" | 262144 WHERE ("Events" & 128) <> 0;""");
            migrationBuilder.Sql("""UPDATE "NotificationChannels" SET "InstantEvents" = "InstantEvents" | 262144 WHERE ("InstantEvents" & 128) <> 0;""");

            migrationBuilder.AddColumn<bool>(
                name: "UntilFix",
                table: "VulnerabilityAcks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "DebianBuild",
                table: "ImageVulnerabilities",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "DebianBuild",
                table: "HostVulnerabilities",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "FixedIn",
                table: "HostVulnerabilities",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KevAction",
                table: "CveInfos",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "KevDueDate",
                table: "CveInfos",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KevNotes",
                table: "CveInfos",
                type: "TEXT",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "VulnerabilityWatches",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    HostId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CveId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Container = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Since = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    StuckNotified = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VulnerabilityWatches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VulnerabilityWatches_Hosts_HostId",
                        column: x => x.HostId,
                        principalTable: "Hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VulnerabilityWatches_HostId_CveId_Container",
                table: "VulnerabilityWatches",
                columns: new[] { "HostId", "CveId", "Container" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""UPDATE "NotificationChannels" SET "Events" = "Events" & ~262144, "InstantEvents" = "InstantEvents" & ~262144;""");

            migrationBuilder.DropTable(
                name: "VulnerabilityWatches");

            migrationBuilder.DropColumn(
                name: "UntilFix",
                table: "VulnerabilityAcks");

            migrationBuilder.DropColumn(
                name: "DebianBuild",
                table: "ImageVulnerabilities");

            migrationBuilder.DropColumn(
                name: "DebianBuild",
                table: "HostVulnerabilities");

            migrationBuilder.DropColumn(
                name: "FixedIn",
                table: "HostVulnerabilities");

            migrationBuilder.DropColumn(
                name: "KevAction",
                table: "CveInfos");

            migrationBuilder.DropColumn(
                name: "KevDueDate",
                table: "CveInfos");

            migrationBuilder.DropColumn(
                name: "KevNotes",
                table: "CveInfos");
        }
    }
}
