using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace DownloadManager.Core.Migrations;
[DbContext(typeof(DownloadDbContext))]
[Migration("20261028130000_AddLanguage")]
public sealed class AddLanguage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<string>(name: "Language", table: "Settings", type: "TEXT", nullable: false, defaultValue: "fa");
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "Language", table: "Settings");
}
