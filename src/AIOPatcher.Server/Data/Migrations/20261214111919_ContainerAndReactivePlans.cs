using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ContainerAndReactivePlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IgnoreFreezes",
                table: "Runbooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Reactive",
                table: "Runbooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Target",
                table: "Runbooks",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "System");

            migrationBuilder.AddColumn<int>(
                name: "TriggerCooldownHours",
                table: "Runbooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 12);

            migrationBuilder.AddColumn<int>(
                name: "TriggerDelayHours",
                table: "Runbooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Triggers",
                table: "Runbooks",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TriggersEnabled",
                table: "Runbooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ContainerExclude",
                table: "RunbookWaves",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContainerInclude",
                table: "RunbookWaves",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Target",
                table: "RunbookRuns",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "System");

            migrationBuilder.AddColumn<string>(
                name: "TriggerReason",
                table: "RunbookRuns",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContainerExclude",
                table: "RunbookRunWaves",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContainerInclude",
                table: "RunbookRunWaves",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Containers",
                table: "RunbookRunItems",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RunbookTriggerHits",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RunbookId = table.Column<Guid>(type: "TEXT", nullable: false),
                    HostId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Key = table.Column<string>(type: "TEXT", maxLength: 700, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                    Container = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    FirstSeenAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    GoneSince = table.Column<DateTime>(type: "TEXT", nullable: true),
                    HandledAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunbookTriggerHits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunbookTriggerHits_Hosts_HostId",
                        column: x => x.HostId,
                        principalTable: "Hosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RunbookTriggerHits_Runbooks_RunbookId",
                        column: x => x.RunbookId,
                        principalTable: "Runbooks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RunbookTriggerHits_HostId",
                table: "RunbookTriggerHits",
                column: "HostId");

            migrationBuilder.CreateIndex(
                name: "IX_RunbookTriggerHits_RunbookId_HostId_Key",
                table: "RunbookTriggerHits",
                columns: new[] { "RunbookId", "HostId", "Key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RunbookTriggerHits");

            migrationBuilder.DropColumn(
                name: "IgnoreFreezes",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "Reactive",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "Target",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "TriggerCooldownHours",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "TriggerDelayHours",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "Triggers",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "TriggersEnabled",
                table: "Runbooks");

            migrationBuilder.DropColumn(
                name: "ContainerExclude",
                table: "RunbookWaves");

            migrationBuilder.DropColumn(
                name: "ContainerInclude",
                table: "RunbookWaves");

            migrationBuilder.DropColumn(
                name: "Target",
                table: "RunbookRuns");

            migrationBuilder.DropColumn(
                name: "TriggerReason",
                table: "RunbookRuns");

            migrationBuilder.DropColumn(
                name: "ContainerExclude",
                table: "RunbookRunWaves");

            migrationBuilder.DropColumn(
                name: "ContainerInclude",
                table: "RunbookRunWaves");

            migrationBuilder.DropColumn(
                name: "Containers",
                table: "RunbookRunItems");
        }
    }
}
