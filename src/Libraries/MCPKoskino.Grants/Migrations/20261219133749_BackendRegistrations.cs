using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MCPKoskino.Grants.Migrations;

/// <inheritdoc />
public partial class _20261219133749_BackendRegistrations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "registrations",
            schema: "backend_auth",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                Claim = table.Column<Guid>(type: "uuid", nullable: false),
                Started = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Payload = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_registrations", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "registrations",
            schema: "backend_auth");
    }
}
