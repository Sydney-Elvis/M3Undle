using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace M3Undle.Web.Data.Migrations;

/// <inheritdoc />
public partial class AddLogins : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "display_name",
            table: "endpoint_credentials",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "last_used_utc",
            table: "endpoint_credentials",
            type: "TEXT",
            nullable: true);

        // Until now a login was switched off together with the login requirement and could not be disabled on its own.
        migrationBuilder.Sql("UPDATE endpoint_credentials SET enabled = 1;");
        migrationBuilder.Sql("UPDATE endpoint_access_bindings SET enabled = 1;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "display_name",
            table: "endpoint_credentials");

        migrationBuilder.DropColumn(
            name: "last_used_utc",
            table: "endpoint_credentials");
    }
}
