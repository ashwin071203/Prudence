using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Prudence.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Ingestion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_sync_at",
                table: "integration_installations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_sync_status",
                table: "integration_installations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_sync_succeeded_at",
                table: "integration_installations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "sync_interval_minutes",
                table: "integration_installations",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "raw_records",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_key = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    stream = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    external_id = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    data = table.Column<string>(type: "jsonb", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    source_url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    provider_updated_at = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    connector_key = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    connector_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    retrieved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    search_text = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_raw_records", x => x.id);
                    table.ForeignKey(
                        name: "fk_raw_records_integration_installations_installation_id",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sync_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    requested_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resource_keys = table.Column<List<string>>(type: "text[]", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    resources_total = table.Column<int>(type: "integer", nullable: false),
                    resources_done = table.Column<int>(type: "integer", nullable: false),
                    resources_failed = table.Column<int>(type: "integer", nullable: false),
                    records_read = table.Column<long>(type: "bigint", nullable: false),
                    records_created = table.Column<long>(type: "bigint", nullable: false),
                    records_updated = table.Column<long>(type: "bigint", nullable: false),
                    records_unchanged = table.Column<long>(type: "bigint", nullable: false),
                    records_deleted = table.Column<long>(type: "bigint", nullable: false),
                    cap_reached = table.Column<bool>(type: "boolean", nullable: false),
                    message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    warnings = table.Column<List<string>>(type: "text[]", nullable: false),
                    results = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_jobs", x => x.id);
                    table.ForeignKey(
                        name: "fk_sync_jobs_integration_installations_installation_id",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sync_states",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_key = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: false),
                    state_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    cursor = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_states", x => x.id);
                    table.ForeignKey(
                        name: "fk_sync_states_integration_installations_installation_id",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "raw_record_versions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    data = table.Column<string>(type: "jsonb", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    deleted = table.Column<bool>(type: "boolean", nullable: false),
                    retrieved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    job_id = table.Column<Guid>(type: "uuid", nullable: true),
                    archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_raw_record_versions", x => x.id);
                    table.ForeignKey(
                        name: "fk_raw_record_versions_raw_records_record_id",
                        column: x => x.record_id,
                        principalTable: "raw_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_raw_record_versions_organization_id",
                table: "raw_record_versions",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_raw_record_versions_record_id_version",
                table: "raw_record_versions",
                columns: new[] { "record_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_raw_records_installation_id_resource_key_last_job_id",
                table: "raw_records",
                columns: new[] { "installation_id", "resource_key", "last_job_id" });

            migrationBuilder.CreateIndex(
                name: "ix_raw_records_installation_id_resource_key_stream_external_id",
                table: "raw_records",
                columns: new[] { "installation_id", "resource_key", "stream", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_raw_records_organization_id_changed_at",
                table: "raw_records",
                columns: new[] { "organization_id", "changed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_raw_records_search_text",
                table: "raw_records",
                column: "search_text")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_installation_id_created_at",
                table: "sync_jobs",
                columns: new[] { "installation_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_one_active_per_installation",
                table: "sync_jobs",
                column: "installation_id",
                unique: true,
                filter: "status in ('queued', 'running')");

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_organization_id_created_at",
                table: "sync_jobs",
                columns: new[] { "organization_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_jobs_status_created_at",
                table: "sync_jobs",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_sync_states_installation_id_resource_key_state_key",
                table: "sync_states",
                columns: new[] { "installation_id", "resource_key", "state_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sync_states_organization_id",
                table: "sync_states",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "raw_record_versions");

            migrationBuilder.DropTable(
                name: "sync_jobs");

            migrationBuilder.DropTable(
                name: "sync_states");

            migrationBuilder.DropTable(
                name: "raw_records");

            migrationBuilder.DropColumn(
                name: "last_sync_at",
                table: "integration_installations");

            migrationBuilder.DropColumn(
                name: "last_sync_status",
                table: "integration_installations");

            migrationBuilder.DropColumn(
                name: "last_sync_succeeded_at",
                table: "integration_installations");

            migrationBuilder.DropColumn(
                name: "sync_interval_minutes",
                table: "integration_installations");
        }
    }
}
