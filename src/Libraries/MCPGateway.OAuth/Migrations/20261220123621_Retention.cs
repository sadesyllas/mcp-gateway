using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPGateway.OAuth.Migrations;

/// <inheritdoc />
public partial class _20261220123621_Retention : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Revision",
            table: "Interactions",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Interactions_Revision",
            table: "Interactions",
            column: "Revision");

        migrationBuilder.Sql("""
            CREATE INDEX token_retention ON "OpenIddictTokens" ("CreationDate", "Id");
            CREATE INDEX token_expiration ON "OpenIddictTokens" ("ExpirationDate");
            CREATE INDEX authorization_retention ON "OpenIddictAuthorizations" ("CreationDate", "Id");
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retired authority cannot be restored.");
}
