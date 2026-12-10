using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DownloadManager.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddAppUpdateSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoCheckUpdates",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoUpdateCheckTime",
                table: "Settings",
                type: "TEXT",
                nullable: false,
                defaultValue: "10:00");

            migrationBuilder.AddColumn<bool>(
                name: "AutoDownloadUpdates",
                table: "Settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsAppUpdate",
                table: "Downloads",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "AppUpdateVersion",
                table: "Downloads",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoCheckUpdates",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AutoUpdateCheckTime",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AutoDownloadUpdates",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "IsAppUpdate",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "AppUpdateVersion",
                table: "Downloads");
        }
    }
}
