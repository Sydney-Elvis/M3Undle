using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace M3Undle.Web.Data.Migrations;

/// <inheritdoc />
public partial class AddSharedGroups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "position",
            table: "profile_group_filters",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "position",
            table: "profile_custom_groups",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "shared_groups",
            columns: table => new
            {
                shared_group_id = table.Column<string>(type: "TEXT", nullable: false),
                name = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                display_name = table.Column<string>(type: "TEXT", nullable: false),
                channel_mode = table.Column<string>(type: "TEXT", nullable: false),
                tracking_policy = table.Column<string>(type: "TEXT", nullable: false),
                tracking_keywords = table.Column<string>(type: "TEXT", nullable: true),
                auto_num_start = table.Column<int>(type: "INTEGER", nullable: true),
                auto_num_end = table.Column<int>(type: "INTEGER", nullable: true),
                created_utc = table.Column<DateTime>(type: "TEXT", nullable: false),
                updated_utc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_shared_groups", x => x.shared_group_id);
            });

        migrationBuilder.CreateTable(
            name: "profile_shared_groups",
            columns: table => new
            {
                profile_id = table.Column<string>(type: "TEXT", nullable: false),
                shared_group_id = table.Column<string>(type: "TEXT", nullable: false),
                position = table.Column<int>(type: "INTEGER", nullable: false),
                created_utc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_profile_shared_groups", x => new { x.profile_id, x.shared_group_id });
                table.ForeignKey(
                    name: "FK_profile_shared_groups_profiles_profile_id",
                    column: x => x.profile_id,
                    principalTable: "profiles",
                    principalColumn: "profile_id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_profile_shared_groups_shared_groups_shared_group_id",
                    column: x => x.shared_group_id,
                    principalTable: "shared_groups",
                    principalColumn: "shared_group_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "shared_group_channels",
            columns: table => new
            {
                shared_group_channel_id = table.Column<string>(type: "TEXT", nullable: false),
                shared_group_id = table.Column<string>(type: "TEXT", nullable: false),
                provider_channel_id = table.Column<string>(type: "TEXT", nullable: false),
                state = table.Column<string>(type: "TEXT", nullable: false),
                position = table.Column<int>(type: "INTEGER", nullable: true),
                channel_number = table.Column<int>(type: "INTEGER", nullable: true),
                display_name_override = table.Column<string>(type: "TEXT", nullable: true),
                tvg_id_override = table.Column<string>(type: "TEXT", nullable: true),
                created_utc = table.Column<DateTime>(type: "TEXT", nullable: false),
                updated_utc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_shared_group_channels", x => x.shared_group_channel_id);
                table.ForeignKey(
                    name: "FK_shared_group_channels_provider_channels_provider_channel_id",
                    column: x => x.provider_channel_id,
                    principalTable: "provider_channels",
                    principalColumn: "provider_channel_id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_shared_group_channels_shared_groups_shared_group_id",
                    column: x => x.shared_group_id,
                    principalTable: "shared_groups",
                    principalColumn: "shared_group_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "shared_group_provider_links",
            columns: table => new
            {
                shared_group_id = table.Column<string>(type: "TEXT", nullable: false),
                provider_group_id = table.Column<string>(type: "TEXT", nullable: false),
                created_utc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_shared_group_provider_links", x => new { x.shared_group_id, x.provider_group_id });
                table.ForeignKey(
                    name: "FK_shared_group_provider_links_provider_groups_provider_group_id",
                    column: x => x.provider_group_id,
                    principalTable: "provider_groups",
                    principalColumn: "provider_group_id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_shared_group_provider_links_shared_groups_shared_group_id",
                    column: x => x.shared_group_id,
                    principalTable: "shared_groups",
                    principalColumn: "shared_group_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "shared_group_channel_sources",
            columns: table => new
            {
                shared_group_channel_id = table.Column<string>(type: "TEXT", nullable: false),
                provider_channel_id = table.Column<string>(type: "TEXT", nullable: false),
                priority = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_shared_group_channel_sources", x => new { x.shared_group_channel_id, x.provider_channel_id });
                table.ForeignKey(
                    name: "FK_shared_group_channel_sources_provider_channels_provider_channel_id",
                    column: x => x.provider_channel_id,
                    principalTable: "provider_channels",
                    principalColumn: "provider_channel_id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_shared_group_channel_sources_shared_group_channels_shared_group_channel_id",
                    column: x => x.shared_group_channel_id,
                    principalTable: "shared_group_channels",
                    principalColumn: "shared_group_channel_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_profile_shared_groups_shared_group_id",
            table: "profile_shared_groups",
            column: "shared_group_id");

        migrationBuilder.CreateIndex(
            name: "IX_shared_group_channel_sources_provider_channel_id",
            table: "shared_group_channel_sources",
            column: "provider_channel_id");

        migrationBuilder.CreateIndex(
            name: "idx_shared_group_channels_unique",
            table: "shared_group_channels",
            columns: new[] { "shared_group_id", "provider_channel_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_shared_group_channels_provider_channel_id",
            table: "shared_group_channels",
            column: "provider_channel_id");

        migrationBuilder.CreateIndex(
            name: "IX_shared_group_provider_links_provider_group_id",
            table: "shared_group_provider_links",
            column: "provider_group_id");

        migrationBuilder.CreateIndex(
            name: "idx_shared_groups_name_unique",
            table: "shared_groups",
            column: "name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "profile_shared_groups");

        migrationBuilder.DropTable(
            name: "shared_group_channel_sources");

        migrationBuilder.DropTable(
            name: "shared_group_provider_links");

        migrationBuilder.DropTable(
            name: "shared_group_channels");

        migrationBuilder.DropTable(
            name: "shared_groups");

        migrationBuilder.DropColumn(
            name: "position",
            table: "profile_group_filters");

        migrationBuilder.DropColumn(
            name: "position",
            table: "profile_custom_groups");
    }
}
