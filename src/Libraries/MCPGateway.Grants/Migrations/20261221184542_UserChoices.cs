using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPGateway.Grants.Migrations;

/// <inheritdoc />
public partial class _20261221184542_UserChoices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FixedName",
            schema: "backend_auth",
            table: "named_mappings",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Directory",
            schema: "backend_auth",
            table: "named_grants",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Assignment",
            schema: "backend_auth",
            table: "logins",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Directory",
            schema: "backend_auth",
            table: "logins",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Previous",
            schema: "backend_auth",
            table: "logins",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Reservation",
            schema: "backend_auth",
            table: "logins",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_named_grants_Directory",
            schema: "backend_auth",
            table: "named_grants",
            column: "Directory");

        migrationBuilder.CreateIndex(
            name: "IX_logins_Assignment",
            schema: "backend_auth",
            table: "logins",
            column: "Assignment");

        migrationBuilder.CreateIndex(
            name: "IX_logins_Directory",
            schema: "backend_auth",
            table: "logins",
            column: "Directory");

        migrationBuilder.CreateIndex(
            name: "IX_logins_Previous",
            schema: "backend_auth",
            table: "logins",
            column: "Previous");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retired authority cannot be restored.");
}
