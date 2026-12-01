using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class OneActiveJobPerHost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Bestehende Doppelungen auflösen, sonst lässt sich der Index nicht anlegen (Status steht als Text
            // in der Spalte). Mehrere laufende Jobs je Host: der zuletzt gestartete bleibt, die übrigen gelten
            // als verloren. Geplante Jobs neben einem laufenden oder älteren geplanten: zurückgezogen.
            migrationBuilder.Sql("""
                UPDATE "Jobs"
                SET "Status" = 'Failed', "FinishedAt" = strftime('%Y-%m-%d %H:%M:%S', 'now'),
                    "Summary" = 'Duplicate job on the same host (removed by an AIOPatcher update).'
                WHERE "Status" = 'Running' AND EXISTS (
                    SELECT 1 FROM "Jobs" AS "o"
                    WHERE "o"."HostId" = "Jobs"."HostId" AND "o"."Status" = 'Running' AND "o"."Id" <> "Jobs"."Id"
                      AND (COALESCE("o"."StartedAt", '') > COALESCE("Jobs"."StartedAt", '')
                           OR (COALESCE("o"."StartedAt", '') = COALESCE("Jobs"."StartedAt", '') AND "o"."Id" > "Jobs"."Id")));
                """);
            migrationBuilder.Sql("""
                UPDATE "Jobs"
                SET "Status" = 'Cancelled', "FinishedAt" = strftime('%Y-%m-%d %H:%M:%S', 'now'), "ProtectedSecret" = NULL,
                    "Summary" = 'Duplicate job on the same host (withdrawn by an AIOPatcher update).'
                WHERE "Status" = 'Queued' AND EXISTS (
                    SELECT 1 FROM "Jobs" AS "o"
                    WHERE "o"."HostId" = "Jobs"."HostId" AND "o"."Id" <> "Jobs"."Id"
                      AND ("o"."Status" = 'Running'
                           OR ("o"."Status" = 'Queued' AND ("o"."CreatedAt" < "Jobs"."CreatedAt"
                                                     OR ("o"."CreatedAt" = "Jobs"."CreatedAt" AND "o"."Id" < "Jobs"."Id")))));
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_HostId_Active",
                table: "Jobs",
                column: "HostId",
                unique: true,
                filter: "\"Status\" IN ('Queued', 'Running')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_HostId_Active",
                table: "Jobs");
        }
    }
}
