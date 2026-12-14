using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Knowz.SelfHosted.Infrastructure.Data.Migrations;

[DbContext(typeof(SelfHostedDbContext))]
[Migration("20261211000002_AddFileStagingOwner")]
public class AddFileStagingOwner : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.AddColumn<Guid>("StagedByUserId", "FileRecords", nullable: true);
        // Reuse the ordinary custody fence for physical pointer and staging changes.
        // Member grants remain independently revocable during a typed archive transaction.
        migration.Sql("""
            CREATE TRIGGER knowz_sh_file_pointer_custody BEFORE INSERT OR DELETE OR UPDATE OF "TenantId", "FileRecordId", "BlobStorageId"
            ON "ShFileObjectReferences" FOR EACH ROW EXECUTE FUNCTION knowz_sh_custody_input_changed();
            CREATE TRIGGER knowz_sh_file_stage_custody BEFORE UPDATE OF "StagedByUserId", "RootFileRecordId"
            ON "FileRecords" FOR EACH ROW
            WHEN (OLD."StagedByUserId" IS DISTINCT FROM NEW."StagedByUserId" OR OLD."RootFileRecordId" IS DISTINCT FROM NEW."RootFileRecordId")
            EXECUTE FUNCTION knowz_sh_custody_input_changed();
            CREATE TRIGGER knowz_sh_file_stage_pointer_custody BEFORE INSERT OR DELETE OR UPDATE OF "TenantId", "BlobStorageId"
            ON "ShSealedFileStages" FOR EACH ROW EXECUTE FUNCTION knowz_sh_custody_input_changed();
            CREATE TRIGGER knowz_sh_file_lineage_custody BEFORE UPDATE OF "RootFileRecordId", "BlobStorageId"
            ON "ShSealedFiles" FOR EACH ROW WHEN (OLD."RootFileRecordId" IS DISTINCT FROM NEW."RootFileRecordId" OR OLD."BlobStorageId" IS DISTINCT FROM NEW."BlobStorageId")
            EXECUTE FUNCTION knowz_sh_custody_input_changed();
            """);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.Sql("""
            DROP TRIGGER knowz_sh_file_stage_pointer_custody ON "ShSealedFileStages";
            DROP TRIGGER knowz_sh_file_lineage_custody ON "ShSealedFiles";
            DROP TRIGGER knowz_sh_file_stage_custody ON "FileRecords";
            DROP TRIGGER knowz_sh_file_pointer_custody ON "ShFileObjectReferences";
            """);
        migration.DropColumn("StagedByUserId", "FileRecords");
    }
}
