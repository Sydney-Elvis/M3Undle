using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace M3Undle.Web.Data.Migrations;

/// <inheritdoc />
public partial class AddCatalogSelection : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "movies_mode",
            table: "profiles",
            type: "TEXT",
            nullable: false,
            defaultValue: "all");

        migrationBuilder.AddColumn<string>(
            name: "series_mode",
            table: "profiles",
            type: "TEXT",
            nullable: false,
            defaultValue: "all");

        // Left over from early betas, where a row meant something else. Nothing has used them since.
        migrationBuilder.Sql("DELETE FROM profile_catalog_group_filters;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "movies_mode",
            table: "profiles");

        migrationBuilder.DropColumn(
            name: "series_mode",
            table: "profiles");
    }
}
