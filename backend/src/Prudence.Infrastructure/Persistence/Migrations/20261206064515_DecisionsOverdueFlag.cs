using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Prudence.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DecisionsOverdueFlag : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "overdue_notified_at",
                table: "action_tasks",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "overdue_notified_at",
                table: "action_tasks");
        }
    }
}
