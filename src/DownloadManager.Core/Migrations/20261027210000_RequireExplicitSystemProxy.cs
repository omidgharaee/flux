using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DownloadManager.Core.Migrations;

[DbContext(typeof(DownloadDbContext))]
[Migration("20261027210000_RequireExplicitSystemProxy")]
public sealed class RequireExplicitSystemProxy : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Old databases cannot distinguish the former default from an explicit choice.
        migrationBuilder.Sql("UPDATE Settings SET ProxyMode = 1 WHERE ProxyMode = 0;");
    }

    protected override void Down(MigrationBuilder migrationBuilder) { }
}
