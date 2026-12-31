using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace M3Undle.Web.Data.Migrations;

/// <inheritdoc />
public partial class AddLoginLimits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "login_max_streams",
            table: "site_settings",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "last_address",
            table: "endpoint_credentials",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "last_endpoint",
            table: "endpoint_credentials",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "last_user_agent",
            table: "endpoint_credentials",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "max_streams",
            table: "endpoint_credentials",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "login_max_streams",
            table: "site_settings");

        migrationBuilder.DropColumn(
            name: "last_address",
            table: "endpoint_credentials");

        migrationBuilder.DropColumn(
            name: "last_endpoint",
            table: "endpoint_credentials");

        migrationBuilder.DropColumn(
            name: "last_user_agent",
            table: "endpoint_credentials");

        migrationBuilder.DropColumn(
            name: "max_streams",
            table: "endpoint_credentials");
    }
}
