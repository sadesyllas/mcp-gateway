using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPGateway.Grants.Migrations;

/// <inheritdoc />
public partial class _20261219214144_MappingRevisions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "mappings",
            schema: "backend_auth",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_mappings", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "mappings",
            schema: "backend_auth");
    }
}
