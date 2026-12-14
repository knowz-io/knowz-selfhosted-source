using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Knowz.SelfHosted.Infrastructure.Data.Migrations;

[DbContext(typeof(SelfHostedDbContext))]
[Migration("20261211000001_SerializeOrdinaryCustody")]
public class SerializeOrdinaryCustody : Migration
{
    // These are the inputs to OrdinaryWriteCustody and SelfHostedInlineSyncPolicy. Triggers
    // include typed imports and administrative writers without requiring application callbacks.
    private static readonly (string Table, string[] Columns)[] Inputs =
    [
        ("Vaults", ["TenantId", "Id", "IsDeleted"]),
        ("KnowledgeItems", ["TenantId", "Id", "IsDeleted", "EncryptedFieldsJson", "PortableRecoveryState"]),
        ("KnowledgeVaults", ["TenantId", "KnowledgeId", "VaultId"]),
        ("ShVaultCryptoContextLinks", ["TenantId", "DestinationVaultId"]),
        ("ShSealedKnowledge", ["TenantId", "KnowledgeId", "IsDeleted"]),
        ("ShSealedFiles", ["TenantId", "Id", "KnowledgeId", "VaultId", "IsDeleted"]),
        ("ShPayloadKeyReferences", ["TenantId", "OwnerKind", "OwnerId", "Role", "IsDeleted"]),
        ("ShSealedComments", ["TenantId", "Id", "OriginalCommentId", "LineageScope", "KnowledgeId", "IsDeleted"]),
        ("Comments", ["TenantId", "Id", "KnowledgeId", "PlatformData", "IsDeleted"]),
        ("FileRecords", ["TenantId", "Id", "EncryptedFieldsJson", "IsDeleted"]),
        ("FileAttachments", ["TenantId", "KnowledgeId", "CommentId", "FileRecordId"]),
        ("ShSealedAttachments", ["TenantId", "KnowledgeId", "CommentId", "FileRecordId", "IsDeleted"])
    ];

    protected override void Up(MigrationBuilder migration)
    {
        migration.Sql("""
            CREATE TABLE knowz_sh_custody_fences (tenant_id uuid PRIMARY KEY, last_writer xid8 NOT NULL);
            CREATE FUNCTION knowz_sh_lock_ordinary_custody(tenant uuid) RETURNS void LANGUAGE sql AS $$
                INSERT INTO knowz_sh_custody_fences AS f (tenant_id, last_writer)
                VALUES (tenant, pg_current_xact_id())
                ON CONFLICT (tenant_id) DO UPDATE SET last_writer = EXCLUDED.last_writer
                WHERE f.last_writer <> EXCLUDED.last_writer;
            $$;

            CREATE FUNCTION knowz_sh_custody_input_changed() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE previous uuid; incoming uuid;
            BEGIN
                IF TG_OP <> 'INSERT' THEN previous := OLD."TenantId"; END IF;
                IF TG_OP <> 'DELETE' THEN incoming := NEW."TenantId"; END IF;
                PERFORM knowz_sh_lock_ordinary_custody(LEAST(previous, incoming));
                IF previous IS NOT NULL AND incoming IS NOT NULL AND previous <> incoming THEN
                    PERFORM knowz_sh_lock_ordinary_custody(GREATEST(previous, incoming));
                END IF;
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
            END;
            $$;
            """);
        foreach (var (table, columns) in Inputs)
        {
            var updateColumns = string.Join(", ", columns.Select(column => $"\"{column}\""));
            var changed = string.Join(" OR ", columns.Select(column => $"OLD.\"{column}\" IS DISTINCT FROM NEW.\"{column}\""));
            migration.Sql($"""
                CREATE TRIGGER knowz_sh_custody_input BEFORE INSERT OR DELETE
                ON "{table}" FOR EACH ROW EXECUTE FUNCTION knowz_sh_custody_input_changed();
                CREATE TRIGGER knowz_sh_custody_update BEFORE UPDATE OF {updateColumns}
                ON "{table}" FOR EACH ROW WHEN ({changed}) EXECUTE FUNCTION knowz_sh_custody_input_changed();
                """);
        }
    }

    protected override void Down(MigrationBuilder migration)
    {
        foreach (var (table, _) in Inputs)
            migration.Sql($"DROP TRIGGER knowz_sh_custody_input ON \"{table}\"; DROP TRIGGER knowz_sh_custody_update ON \"{table}\";");
        migration.Sql("""
            DROP FUNCTION knowz_sh_custody_input_changed();
            DROP FUNCTION knowz_sh_lock_ordinary_custody(uuid);
            DROP TABLE knowz_sh_custody_fences;
            """);
    }
}
