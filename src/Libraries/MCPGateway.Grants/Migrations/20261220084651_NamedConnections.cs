using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPGateway.Grants.Migrations;

/// <inheritdoc />
public partial class _20261220084651_NamedConnections : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Run offline in the migration transaction. Retire every old ownership and
        // wizard revision even when two portals appeared to hold the same account.
        migrationBuilder.Sql("""
            TRUNCATE backend_auth.grants, backend_auth.logins, backend_auth.mappings, backend_auth.continuations
            """);

        migrationBuilder.DropPrimaryKey(
            name: "PK_mappings",
            schema: "backend_auth",
            table: "mappings");

        migrationBuilder.DropPrimaryKey(
            name: "PK_grants",
            schema: "backend_auth",
            table: "grants");

        migrationBuilder.RenameTable(
            name: "mappings",
            schema: "backend_auth",
            newName: "named_mappings",
            newSchema: "backend_auth");

        migrationBuilder.RenameTable(
            name: "grants",
            schema: "backend_auth",
            newName: "named_grants",
            newSchema: "backend_auth");

        migrationBuilder.RenameIndex(
            name: "IX_grants_ExpiresAt",
            schema: "backend_auth",
            table: "named_grants",
            newName: "IX_named_grants_ExpiresAt");

        migrationBuilder.AddPrimaryKey(
            name: "PK_named_mappings",
            schema: "backend_auth",
            table: "named_mappings",
            column: "Id");

        migrationBuilder.AddPrimaryKey(
            name: "PK_named_grants",
            schema: "backend_auth",
            table: "named_grants",
            column: "Owner");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Portal-bound authority cannot be restored.");
}
