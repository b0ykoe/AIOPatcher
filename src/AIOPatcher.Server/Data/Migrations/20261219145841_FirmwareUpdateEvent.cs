using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class FirmwareUpdateEvent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // OPNsense-Updates kamen bisher als "Neue Security-Updates" (16): Wer die bekommt, soll sie weiter bekommen (131072)
            migrationBuilder.Sql("""UPDATE "NotificationChannels" SET "Events" = "Events" | 131072 WHERE ("Events" & 16) <> 0;""");
            migrationBuilder.Sql("""UPDATE "NotificationChannels" SET "InstantEvents" = "InstantEvents" | 131072 WHERE ("InstantEvents" & 16) <> 0;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""UPDATE "NotificationChannels" SET "Events" = "Events" & ~131072, "InstantEvents" = "InstantEvents" & ~131072;""");
        }
    }
}
