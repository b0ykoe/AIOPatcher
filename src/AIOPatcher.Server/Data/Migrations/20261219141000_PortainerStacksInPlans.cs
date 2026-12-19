using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class PortainerStacksInPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "KeepContainers",
                table: "StackUpdateJobs",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NotAfter",
                table: "StackUpdateJobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RunItemId",
                table: "StackUpdateJobs",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IncludePortainerStacks",
                table: "RunbookWaves",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IncludePortainerStacks",
                table: "RunbookRunWaves",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Note",
                table: "RunbookRunItems",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemoteDigestSince",
                table: "ImageChecks",
                type: "TEXT",
                nullable: true);

            // Seit wann es die bekannten Images gibt, steht nirgends: ab der letzten Prüfung zählen, dann wartet ein Plan eher zu lange
            migrationBuilder.Sql("""UPDATE "ImageChecks" SET "RemoteDigestSince" = "CheckedAt" WHERE "RemoteDigest" IS NOT NULL;""");

            migrationBuilder.CreateIndex(
                name: "IX_StackUpdateJobs_RunItemId",
                table: "StackUpdateJobs",
                column: "RunItemId");

            migrationBuilder.AddForeignKey(
                name: "FK_StackUpdateJobs_RunbookRunItems_RunItemId",
                table: "StackUpdateJobs",
                column: "RunItemId",
                principalTable: "RunbookRunItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_StackUpdateJobs_RunbookRunItems_RunItemId",
                table: "StackUpdateJobs");

            migrationBuilder.DropIndex(
                name: "IX_StackUpdateJobs_RunItemId",
                table: "StackUpdateJobs");

            migrationBuilder.DropColumn(
                name: "KeepContainers",
                table: "StackUpdateJobs");

            migrationBuilder.DropColumn(
                name: "NotAfter",
                table: "StackUpdateJobs");

            migrationBuilder.DropColumn(
                name: "RunItemId",
                table: "StackUpdateJobs");

            migrationBuilder.DropColumn(
                name: "IncludePortainerStacks",
                table: "RunbookWaves");

            migrationBuilder.DropColumn(
                name: "IncludePortainerStacks",
                table: "RunbookRunWaves");

            migrationBuilder.DropColumn(
                name: "Note",
                table: "RunbookRunItems");

            migrationBuilder.DropColumn(
                name: "RemoteDigestSince",
                table: "ImageChecks");
        }
    }
}
