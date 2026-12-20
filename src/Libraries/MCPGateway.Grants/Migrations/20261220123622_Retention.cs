using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPGateway.Grants.Migrations;

/// <inheritdoc />
public partial class _20261220123622_Retention : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Revision",
            schema: "backend_auth",
            table: "named_grants",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Revision",
            schema: "backend_auth",
            table: "logins",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Revision",
            schema: "backend_auth",
            table: "continuations",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_registrations_Started",
            schema: "backend_auth",
            table: "registrations",
            column: "Started",
            filter: "\"Payload\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_named_grants_Revision",
            schema: "backend_auth",
            table: "named_grants",
            column: "Revision");

        migrationBuilder.CreateIndex(
            name: "IX_logins_Revision",
            schema: "backend_auth",
            table: "logins",
            column: "Revision");

        migrationBuilder.CreateIndex(
            name: "IX_continuations_Revision",
            schema: "backend_auth",
            table: "continuations",
            column: "Revision");

        migrationBuilder.Sql("""
            CREATE TABLE backend_auth.deployment (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                identity_id uuid NOT NULL DEFAULT gen_random_uuid(),
                generation uuid NOT NULL DEFAULT gen_random_uuid(),
                accepted text, pending text
            );
            INSERT INTO backend_auth.deployment DEFAULT VALUES;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retired authority cannot be restored.");
}
