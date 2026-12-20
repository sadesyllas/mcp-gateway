using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPGateway.Grants.Migrations;

/// <inheritdoc />
public partial class _20261219122748_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "backend_auth");

        migrationBuilder.CreateTable(
            name: "grants",
            schema: "backend_auth",
            columns: table => new
            {
                Owner = table.Column<string>(type: "text", nullable: false),
                Binding = table.Column<string>(type: "text", nullable: false),
                Payload = table.Column<byte[]>(type: "bytea", nullable: false),
                Permissions = table.Column<byte[]>(type: "bytea", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_grants", x => x.Owner);
            });

        migrationBuilder.CreateTable(
            name: "logins",
            schema: "backend_auth",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                Owner = table.Column<string>(type: "text", nullable: false),
                Payload = table.Column<byte[]>(type: "bytea", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_logins", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_grants_ExpiresAt",
            schema: "backend_auth",
            table: "grants",
            column: "ExpiresAt");

        migrationBuilder.CreateIndex(
            name: "IX_logins_ExpiresAt",
            schema: "backend_auth",
            table: "logins",
            column: "ExpiresAt");

        migrationBuilder.CreateIndex(
            name: "IX_logins_Owner",
            schema: "backend_auth",
            table: "logins",
            column: "Owner");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "grants",
            schema: "backend_auth");

        migrationBuilder.DropTable(
            name: "logins",
            schema: "backend_auth");
    }
}
