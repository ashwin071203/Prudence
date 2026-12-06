using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Prudence.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Predictions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "prediction_models",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    algorithm = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    metrics = table.Column<string>(type: "jsonb", nullable: false),
                    features = table.Column<string>(type: "jsonb", nullable: false),
                    data_summary = table.Column<string>(type: "jsonb", nullable: false),
                    rows = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    blob = table.Column<byte[]>(type: "bytea", nullable: true),
                    signature = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    versions = table.Column<string>(type: "jsonb", nullable: true),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    trained_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    trained_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_prediction_models", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "simulations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    container_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    cloned_from_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_simulations", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "predictions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    model_id = table.Column<Guid>(type: "uuid", nullable: true),
                    model_version = table.Column<int>(type: "integer", nullable: true),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: false),
                    basis = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    made_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    target_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    value = table.Column<double>(type: "double precision", nullable: true),
                    lower = table.Column<double>(type: "double precision", nullable: true),
                    upper = table.Column<double>(type: "double precision", nullable: true),
                    probability = table.Column<double>(type: "double precision", nullable: true),
                    unit = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    factors = table.Column<string>(type: "jsonb", nullable: false),
                    features_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    actual = table.Column<double>(type: "double precision", nullable: true),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    absolute_error = table.Column<double>(type: "double precision", nullable: true),
                    within_interval = table.Column<bool>(type: "boolean", nullable: true),
                    note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_predictions", x => x.id);
                    table.ForeignKey(
                        name: "fk_predictions_prediction_models_model_id",
                        column: x => x.model_id,
                        principalTable: "prediction_models",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "simulation_scenarios",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    simulation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    is_baseline = table.Column<bool>(type: "boolean", nullable: false),
                    parameters = table.Column<string>(type: "jsonb", nullable: false),
                    result = table.Column<string>(type: "jsonb", nullable: false),
                    data_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    computed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_simulation_scenarios", x => x.id);
                    table.ForeignKey(
                        name: "fk_simulation_scenarios_simulations_simulation_id",
                        column: x => x.simulation_id,
                        principalTable: "simulations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_prediction_models_organization_id_kind",
                table: "prediction_models",
                columns: new[] { "organization_id", "kind" },
                unique: true,
                filter: "active");

            migrationBuilder.CreateIndex(
                name: "ix_prediction_models_organization_id_kind_version",
                table: "prediction_models",
                columns: new[] { "organization_id", "kind", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_predictions_model_id",
                table: "predictions",
                column: "model_id");

            migrationBuilder.CreateIndex(
                name: "ix_predictions_organization_id_kind_status",
                table: "predictions",
                columns: new[] { "organization_id", "kind", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_predictions_subject_id_kind_made_at",
                table: "predictions",
                columns: new[] { "subject_id", "kind", "made_at" });

            migrationBuilder.CreateIndex(
                name: "ix_simulation_scenarios_simulation_id",
                table: "simulation_scenarios",
                column: "simulation_id");

            migrationBuilder.CreateIndex(
                name: "ix_simulations_organization_id_updated_at",
                table: "simulations",
                columns: new[] { "organization_id", "updated_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "predictions");

            migrationBuilder.DropTable(
                name: "simulation_scenarios");

            migrationBuilder.DropTable(
                name: "prediction_models");

            migrationBuilder.DropTable(
                name: "simulations");
        }
    }
}
