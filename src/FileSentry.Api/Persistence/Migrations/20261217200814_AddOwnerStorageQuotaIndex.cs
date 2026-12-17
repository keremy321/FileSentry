using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FileSentry.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOwnerStorageQuotaIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FileRecords_OwnerId",
                table: "FileRecords");

            migrationBuilder.CreateIndex(
                name: "IX_FileRecords_OwnerId_StorageState",
                table: "FileRecords",
                columns: new[] { "OwnerId", "StorageState" })
                .Annotation("Npgsql:IndexInclude", new[] { "SizeBytes" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FileRecords_OwnerId_StorageState",
                table: "FileRecords");

            migrationBuilder.CreateIndex(
                name: "IX_FileRecords_OwnerId",
                table: "FileRecords",
                column: "OwnerId");
        }
    }
}
