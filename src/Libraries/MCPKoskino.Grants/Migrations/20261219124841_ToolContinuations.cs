using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPKoskino.Grants.Migrations;

/// <inheritdoc />
public partial class _20261219124841_ToolContinuations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "continuations",
            schema: "backend_auth",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                Payload = table.Column<byte[]>(type: "bytea", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_continuations", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_continuations_ExpiresAt",
            schema: "backend_auth",
            table: "continuations",
            column: "ExpiresAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "continuations",
            schema: "backend_auth");
    }
}
