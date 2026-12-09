using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace DownloadManager.Core.Migrations;
[DbContext(typeof(DownloadDbContext))]
[Migration("20261028150000_AddBrowserFileTypes")]
public sealed class AddBrowserFileTypes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<string>(name: "BrowserFileTypes", table: "Settings", type: "TEXT", nullable: false, defaultValue: BrowserFileTypes.Default);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "BrowserFileTypes", table: "Settings");
}
