using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Prudence.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Knowledge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "normalization_error",
                table: "raw_records",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "normalized_at",
                table: "raw_records",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "normalized_pipeline",
                table: "raw_records",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "normalized_version",
                table: "raw_records",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "entities",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    key = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    ref_key = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    status = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    status_category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    attributes = table.Column<string>(type: "jsonb", nullable: false),
                    source_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    connector_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    primary_record_id = table.Column<Guid>(type: "uuid", nullable: true),
                    normalizer_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    source_created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source_updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    is_stub = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at_source = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    outdated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    outdated_note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    outdated_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    merged_into_id = table.Column<Guid>(type: "uuid", nullable: true),
                    search_text = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_entities", x => x.id);
                    table.ForeignKey(
                        name: "fk_entities_integration_installations_installation_id",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_entities_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_entities_raw_records_primary_record_id",
                        column: x => x.primary_record_id,
                        principalTable: "raw_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "unresolved_references",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ref_key = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_unresolved_references", x => x.id);
                    table.ForeignKey(
                        name: "fk_unresolved_references_raw_records_source_record_id",
                        column: x => x.source_record_id,
                        principalTable: "raw_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "identity_suggestions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_a_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_b_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    detail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    decided_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_identity_suggestions", x => x.id);
                    table.ForeignKey(
                        name: "fk_identity_suggestions_entities_person_a_id",
                        column: x => x.person_a_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_identity_suggestions_entities_person_b_id",
                        column: x => x.person_b_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "person_identities",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    @namespace = table.Column<string>(name: "namespace", type: "character varying(80)", maxLength: 80, nullable: false),
                    external_id = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    handle = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    is_bot = table.Column<bool>(type: "boolean", nullable: false),
                    method = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_person_identities", x => x.id);
                    table.ForeignKey(
                        name: "fk_person_identities_entities_person_id",
                        column: x => x.person_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_person_identities_integration_installations_installation_id",
                        column: x => x.installation_id,
                        principalTable: "integration_installations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "memory_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    raw_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    record_version = table.Column<int>(type: "integer", nullable: false),
                    chunk_index = table.Column<int>(type: "integer", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: true),
                    author_id = table.Column<Guid>(type: "uuid", nullable: true),
                    via_identity_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    tags = table.Column<string[]>(type: "text[]", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    normalizer_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    outdated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    outdated_note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    outdated_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    embedding_model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    embedded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_memory_items", x => x.id);
                    table.ForeignKey(
                        name: "fk_memory_items_entities_author_id",
                        column: x => x.author_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_memory_items_entities_entity_id",
                        column: x => x.entity_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_memory_items_person_identities_via_identity_id",
                        column: x => x.via_identity_id,
                        principalTable: "person_identities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_memory_items_raw_records_raw_record_id",
                        column: x => x.raw_record_id,
                        principalTable: "raw_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "relationships",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    from_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    to_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_record_id = table.Column<Guid>(type: "uuid", nullable: true),
                    source_record_version = table.Column<int>(type: "integer", nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    explicit_period = table.Column<bool>(type: "boolean", nullable: false),
                    method = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    confidence = table.Column<double>(type: "double precision", nullable: false),
                    normalizer_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    via_identity_id = table.Column<Guid>(type: "uuid", nullable: true),
                    rejected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    rejected_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    rejected_reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_relationships", x => x.id);
                    table.ForeignKey(
                        name: "fk_relationships_entities_from_id",
                        column: x => x.from_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_relationships_entities_to_id",
                        column: x => x.to_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_relationships_person_identities_via_identity_id",
                        column: x => x.via_identity_id,
                        principalTable: "person_identities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_relationships_raw_records_source_record_id",
                        column: x => x.source_record_id,
                        principalTable: "raw_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "timeline_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    summary = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    via_identity_id = table.Column<Guid>(type: "uuid", nullable: true),
                    data = table.Column<string>(type: "jsonb", nullable: true),
                    source_record_id = table.Column<Guid>(type: "uuid", nullable: true),
                    normalizer_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_timeline_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_timeline_events_entities_actor_id",
                        column: x => x.actor_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_timeline_events_entities_entity_id",
                        column: x => x.entity_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_timeline_events_person_identities_via_identity_id",
                        column: x => x.via_identity_id,
                        principalTable: "person_identities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_timeline_events_raw_records_source_record_id",
                        column: x => x.source_record_id,
                        principalTable: "raw_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_entities_installation_id",
                table: "entities",
                column: "installation_id");

            migrationBuilder.CreateIndex(
                name: "ix_entities_organization_id_key",
                table: "entities",
                columns: new[] { "organization_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_entities_organization_id_kind",
                table: "entities",
                columns: new[] { "organization_id", "kind" });

            migrationBuilder.CreateIndex(
                name: "ix_entities_organization_id_ref_key",
                table: "entities",
                columns: new[] { "organization_id", "ref_key" });

            migrationBuilder.CreateIndex(
                name: "ix_entities_primary_record_id",
                table: "entities",
                column: "primary_record_id");

            migrationBuilder.CreateIndex(
                name: "ix_entities_search_text",
                table: "entities",
                column: "search_text")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_identity_suggestions_organization_id_person_a_id_person_b_id",
                table: "identity_suggestions",
                columns: new[] { "organization_id", "person_a_id", "person_b_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_identity_suggestions_organization_id_status",
                table: "identity_suggestions",
                columns: new[] { "organization_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_identity_suggestions_person_a_id",
                table: "identity_suggestions",
                column: "person_a_id");

            migrationBuilder.CreateIndex(
                name: "ix_identity_suggestions_person_b_id",
                table: "identity_suggestions",
                column: "person_b_id");

            migrationBuilder.CreateIndex(
                name: "ix_memory_items_author_id",
                table: "memory_items",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "ix_memory_items_entity_id",
                table: "memory_items",
                column: "entity_id");

            migrationBuilder.CreateIndex(
                name: "ix_memory_items_organization_id_occurred_at",
                table: "memory_items",
                columns: new[] { "organization_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_memory_items_raw_record_id_record_version_chunk_index",
                table: "memory_items",
                columns: new[] { "raw_record_id", "record_version", "chunk_index" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_memory_items_tags",
                table: "memory_items",
                column: "tags")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_memory_items_via_identity_id",
                table: "memory_items",
                column: "via_identity_id");

            migrationBuilder.CreateIndex(
                name: "ix_person_identities_installation_id",
                table: "person_identities",
                column: "installation_id");

            migrationBuilder.CreateIndex(
                name: "ix_person_identities_organization_id_email",
                table: "person_identities",
                columns: new[] { "organization_id", "email" });

            migrationBuilder.CreateIndex(
                name: "ix_person_identities_organization_id_namespace_external_id",
                table: "person_identities",
                columns: new[] { "organization_id", "namespace", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_person_identities_person_id",
                table: "person_identities",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_relationships_from_id",
                table: "relationships",
                column: "from_id");

            migrationBuilder.CreateIndex(
                name: "ix_relationships_organization_id_from_id",
                table: "relationships",
                columns: new[] { "organization_id", "from_id" });

            migrationBuilder.CreateIndex(
                name: "ix_relationships_organization_id_to_id",
                table: "relationships",
                columns: new[] { "organization_id", "to_id" });

            migrationBuilder.CreateIndex(
                name: "ix_relationships_source_record_id",
                table: "relationships",
                column: "source_record_id");

            migrationBuilder.CreateIndex(
                name: "ix_relationships_to_id",
                table: "relationships",
                column: "to_id");

            migrationBuilder.CreateIndex(
                name: "ix_relationships_via_identity_id",
                table: "relationships",
                column: "via_identity_id");

            migrationBuilder.CreateIndex(
                name: "ix_timeline_events_actor_id",
                table: "timeline_events",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "ix_timeline_events_entity_id",
                table: "timeline_events",
                column: "entity_id");

            migrationBuilder.CreateIndex(
                name: "ix_timeline_events_organization_id_key",
                table: "timeline_events",
                columns: new[] { "organization_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_timeline_events_organization_id_occurred_at",
                table: "timeline_events",
                columns: new[] { "organization_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_timeline_events_source_record_id",
                table: "timeline_events",
                column: "source_record_id");

            migrationBuilder.CreateIndex(
                name: "ix_timeline_events_via_identity_id",
                table: "timeline_events",
                column: "via_identity_id");

            migrationBuilder.CreateIndex(
                name: "ix_unresolved_references_organization_id_ref_key",
                table: "unresolved_references",
                columns: new[] { "organization_id", "ref_key" });

            migrationBuilder.CreateIndex(
                name: "ix_unresolved_references_source_record_id_ref_key",
                table: "unresolved_references",
                columns: new[] { "source_record_id", "ref_key" },
                unique: true);

            // Managed outside the ORM: the pgvector embedding (768 dimensions, e.g. nomic-embed-text), a generated
            // full-text vector, and the indexes that serve hybrid memory search and the normalization queue.
            migrationBuilder.Sql("ALTER TABLE memory_items ADD COLUMN embedding vector(768);");
            migrationBuilder.Sql("ALTER TABLE memory_items ADD COLUMN search_vector tsvector GENERATED ALWAYS AS (to_tsvector('english', coalesce(title, '') || ' ' || text)) STORED;");
            migrationBuilder.Sql("CREATE INDEX ix_memory_items_search_vector ON memory_items USING gin (search_vector);");
            migrationBuilder.Sql("CREATE INDEX ix_memory_items_embedding ON memory_items USING hnsw (embedding vector_cosine_ops);");
            migrationBuilder.Sql("CREATE INDEX ix_memory_items_pending_embedding ON memory_items (organization_id) WHERE embedded_at IS NULL AND superseded_at IS NULL;");
            migrationBuilder.Sql("CREATE INDEX ix_raw_records_pending_normalization ON raw_records (organization_id) WHERE normalized_version <> version;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_raw_records_pending_normalization;");
            migrationBuilder.DropTable(
                name: "identity_suggestions");

            migrationBuilder.DropTable(
                name: "memory_items");

            migrationBuilder.DropTable(
                name: "relationships");

            migrationBuilder.DropTable(
                name: "timeline_events");

            migrationBuilder.DropTable(
                name: "unresolved_references");

            migrationBuilder.DropTable(
                name: "person_identities");

            migrationBuilder.DropTable(
                name: "entities");

            migrationBuilder.DropColumn(
                name: "normalization_error",
                table: "raw_records");

            migrationBuilder.DropColumn(
                name: "normalized_at",
                table: "raw_records");

            migrationBuilder.DropColumn(
                name: "normalized_pipeline",
                table: "raw_records");

            migrationBuilder.DropColumn(
                name: "normalized_version",
                table: "raw_records");
        }
    }
}
