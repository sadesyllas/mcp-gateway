using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MCPGateway.Grants.Migrations;

/// <summary>Legacy grants cannot establish which client issued their tokens. Drain all old writers first.</summary>
[DbContext(typeof(GrantDatabase))]
[Migration("20261220010000_RegistrationBinding")]
public sealed class RegistrationBinding : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("TRUNCATE backend_auth.grants, backend_auth.logins, backend_auth.registrations");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Retired credentials cannot be restored.");
}
