using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DownloadManager.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadRetryCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DownloadRetryCount",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DownloadRetryCount",
                table: "Settings");
        }
    }
}
