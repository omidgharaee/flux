using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DownloadManager.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadProxy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomProxyHost",
                table: "Downloads",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomProxyMode",
                table: "Downloads",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomProxyPort",
                table: "Downloads",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomProxyProtocol",
                table: "Downloads",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CustomProxyUsername",
                table: "Downloads",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CustomProxyHost",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "CustomProxyMode",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "CustomProxyPort",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "CustomProxyProtocol",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "CustomProxyUsername",
                table: "Downloads");
        }
    }
}
