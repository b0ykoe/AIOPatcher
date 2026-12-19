using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class DebianBuildBackfill : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Wer ein Paket gebaut hat, weiß erst der nächste Abgleich. Bis dahin gilt auf Debian wie bisher Debians Einstufung nach dem
            // Namen; sonst hielte der Server alles für fremd, würde melden und Container-Pläne starten, obwohl nichts zu tun ist.
            migrationBuilder.Sql("""
                UPDATE "ImageVulnerabilities" SET "DebianBuild" = 1
                WHERE "ImageId" IN (SELECT "ImageId" FROM "ImagePackageSets" WHERE "Ecosystem" LIKE 'Debian:%');
                """);
            // Auch Proxmox: Die Version heißt dort "8.3.0 (Debian GNU/Linux 12 (bookworm))"
            migrationBuilder.Sql("""
                UPDATE "HostVulnerabilities" SET "DebianBuild" = 1
                WHERE "HostId" IN (SELECT "Id" FROM "Hosts" WHERE COALESCE("OsName", '') || ' ' || COALESCE("OsVersion", '') LIKE '%Debian%' AND COALESCE("OsName", '') NOT LIKE '%Ubuntu%');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // nichts: Der nächste Abgleich setzt den Wert ohnehin neu
        }
    }
}
