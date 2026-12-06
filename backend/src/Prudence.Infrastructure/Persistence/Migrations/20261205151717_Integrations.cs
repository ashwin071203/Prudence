using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Prudence.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Integrations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "custom_connectors",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    published_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_custom_connectors", x => x.id);
                    table.ForeignKey(
                        name: "fk_custom_connectors_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "custom_connector_versions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    custom_connector_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    spec_json = table.Column<string>(type: "jsonb", nullable: false),
                    author_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_custom_connector_versions", x => x.id);
                    table.ForeignKey(
                        name: "fk_custom_connector_versions_custom_connectors_custom_connecto",
                        column: x => x.custom_connector_id,
                        principalTable: "custom_connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "integration_installations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connector_key = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    connector_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    custom_connector_id = table.Column<Guid>(type: "uuid", nullable: true),
                    display_name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    config_json = table.Column<string>(type: "jsonb", nullable: false),
                    encrypted_credentials = table.Column<string>(type: "text", nullable: true),
                    credential_hints = table.Column<string>(type: "jsonb", nullable: false),
                    credentials_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    credentials_expire_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    identity = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    granted_scopes = table.Column<List<string>>(type: "text[]", nullable: false),
                    warnings = table.Column<List<string>>(type: "text[]", nullable: false),
                    last_check_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    last_check_message = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                    last_checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false),
                    last_discovered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    discovery_limitations = table.Column<List<string>>(type: "text[]", nullable: false),
                    schemas_json = table.Column<string>(type: "jsonb", nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_integration_installations", x => x.id);
                    table.ForeignKey(
                        name: "fk_integration_installations_custom_connectors_custom_connecto",
                        column: x => x.custom_connector_id,
                        principalTable: "custom_connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_integration_installations_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "discovered_resources",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    name = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    type = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    access = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    parent_key = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                    provider_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    estimated_count = table.Column<long>(type: "bigint", nullable: true),
                    limitation_reason = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                    fields_json = table.Column<string>(type: "jsonb", nullable: true),
                    selected = table.Column<bool>(type: "boolean", nullable: false),
                    present = table.Column<bool>(type: "boolean", nullable: false),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_discovered_resources", x => x.id);
                    table.ForeignKey(
                        name: "fk_discovered_resources_integration_installations_installation",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oauth_authorizations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state_hash = table.Column<string>(type: "text", nullable: false),
                    protected_verifier = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_oauth_authorizations", x => x.id);
                    table.ForeignKey(
                        name: "fk_oauth_authorizations_integration_installations_installation",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_custom_connector_versions_custom_connector_id_version",
                table: "custom_connector_versions",
                columns: new[] { "custom_connector_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_custom_connectors_organization_id_key",
                table: "custom_connectors",
                columns: new[] { "organization_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_discovered_resources_installation_id_key",
                table: "discovered_resources",
                columns: new[] { "installation_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_discovered_resources_organization_id",
                table: "discovered_resources",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_integration_installations_custom_connector_id",
                table: "integration_installations",
                column: "custom_connector_id");

            migrationBuilder.CreateIndex(
                name: "ix_integration_installations_organization_id_connector_key",
                table: "integration_installations",
                columns: new[] { "organization_id", "connector_key" });

            migrationBuilder.CreateIndex(
                name: "ix_integration_installations_status",
                table: "integration_installations",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_authorizations_expires_at",
                table: "oauth_authorizations",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_authorizations_installation_id",
                table: "oauth_authorizations",
                column: "installation_id");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_authorizations_state_hash",
                table: "oauth_authorizations",
                column: "state_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "custom_connector_versions");

            migrationBuilder.DropTable(
                name: "discovered_resources");

            migrationBuilder.DropTable(
                name: "oauth_authorizations");

            migrationBuilder.DropTable(
                name: "integration_installations");

            migrationBuilder.DropTable(
                name: "custom_connectors");
        }
    }
}
