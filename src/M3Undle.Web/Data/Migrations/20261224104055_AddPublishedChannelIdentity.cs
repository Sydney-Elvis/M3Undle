using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace M3Undle.Web.Data.Migrations;

/// <inheritdoc />
public partial class AddPublishedChannelIdentity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "idx_canonical_channels_profile_number",
            table: "canonical_channels");

        migrationBuilder.AlterColumn<int>(
            name: "channel_number",
            table: "canonical_channels",
            type: "INTEGER",
            nullable: true,
            oldClrType: typeof(int),
            oldType: "INTEGER");

        migrationBuilder.AddColumn<string>(
            name: "origin_provider_channel_id",
            table: "canonical_channels",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "placement_key",
            table: "canonical_channels",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "tvg_id",
            table: "canonical_channels",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "xtream_id_assignments",
            columns: table => new
            {
                profile_id = table.Column<string>(type: "TEXT", nullable: false),
                kind = table.Column<string>(type: "TEXT", nullable: false),
                numeric_id = table.Column<int>(type: "INTEGER", nullable: false),
                identity = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_xtream_id_assignments", x => new { x.profile_id, x.kind, x.numeric_id });
                table.ForeignKey(
                    name: "FK_xtream_id_assignments_profiles_profile_id",
                    column: x => x.profile_id,
                    principalTable: "profiles",
                    principalColumn: "profile_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "idx_canonical_channels_profile_origin",
            table: "canonical_channels",
            columns: new[] { "profile_id", "origin_provider_channel_id", "placement_key" },
            unique: true,
            filter: "origin_provider_channel_id IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "xtream_id_assignments");

        migrationBuilder.DropIndex(
            name: "idx_canonical_channels_profile_origin",
            table: "canonical_channels");

        migrationBuilder.DropColumn(
            name: "origin_provider_channel_id",
            table: "canonical_channels");

        migrationBuilder.DropColumn(
            name: "placement_key",
            table: "canonical_channels");

        migrationBuilder.DropColumn(
            name: "tvg_id",
            table: "canonical_channels");

        migrationBuilder.AlterColumn<int>(
            name: "channel_number",
            table: "canonical_channels",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0,
            oldClrType: typeof(int),
            oldType: "INTEGER",
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "idx_canonical_channels_profile_number",
            table: "canonical_channels",
            columns: new[] { "profile_id", "channel_number" },
            unique: true);
    }
}
