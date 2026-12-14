using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Knowz.SelfHosted.Infrastructure.Data.Migrations;

[DbContext(typeof(SelfHostedDbContext))]
[Migration("20261210000001_RetainPrimaryWriterSelection")]
public class RetainPrimaryWriterSelection : Migration
{
    protected override void Up(MigrationBuilder migration) =>
        migration.AddColumn<bool>("VerifiedUnselectedImport", "ShVaultCryptoContextLinks", type: "boolean", nullable: false, defaultValue: false);

    protected override void Down(MigrationBuilder migration) =>
        migration.DropColumn("VerifiedUnselectedImport", "ShVaultCryptoContextLinks");
}
