using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIOPatcher.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class JobQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_HostId_Active",
                table: "Jobs");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_HostId_Active",
                table: "Jobs",
                column: "HostId",
                unique: true,
                filter: "\"Status\" = 'Running'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Jobs_HostId_Active",
                table: "Jobs");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_HostId_Active",
                table: "Jobs",
                column: "HostId",
                unique: true,
                filter: "\"Status\" IN ('Queued', 'Running')");
        }
    }
}
