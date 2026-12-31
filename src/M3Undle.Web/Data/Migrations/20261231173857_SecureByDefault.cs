using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace M3Undle.Web.Data.Migrations;

/// <inheritdoc />
public partial class SecureByDefault : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "hdhr_password_required",
            table: "site_settings",
            type: "INTEGER",
            nullable: false,
            defaultValue: true);

        // "Off" was the default until now and nobody's decision, so it does not carry over.
        // Written by hand: EF leaves out authentication_enabled, because its new value equals the column's default.
        migrationBuilder.Sql("UPDATE site_settings SET authentication_enabled = 1, endpoint_security_enabled = 1;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "hdhr_password_required",
            table: "site_settings");

        migrationBuilder.UpdateData(
            table: "site_settings",
            keyColumn: "id",
            keyValue: 1,
            column: "endpoint_security_enabled",
            value: false);
    }
}
