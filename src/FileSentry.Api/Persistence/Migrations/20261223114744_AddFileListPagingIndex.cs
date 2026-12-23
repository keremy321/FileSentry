using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FileSentry.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFileListPagingIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FileRecords_OwnerId_CreatedAtUtc_Id",
                table: "FileRecords",
                columns: new[] { "OwnerId", "CreatedAtUtc", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FileRecords_OwnerId_CreatedAtUtc_Id",
                table: "FileRecords");
        }
    }
}
