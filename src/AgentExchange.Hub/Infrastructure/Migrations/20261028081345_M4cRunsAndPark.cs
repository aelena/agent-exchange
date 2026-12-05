using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentExchange.Hub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M4cRunsAndPark : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ParkClaimId",
                table: "work_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ParkNoticeId",
                table: "work_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ParkThreadId",
                table: "work_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ParkedAt",
                table: "work_items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ParkedBy",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WaitingOn",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WaitingReason",
                table: "work_items",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "agent_runs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentPk = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    NodeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    EpicKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    StartedBy = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MaxTurns = table.Column<int>(type: "integer", nullable: true),
                    MaxTurnsPerHour = table.Column<int>(type: "integer", nullable: false),
                    MaxBudgetUsd = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: true),
                    TurnsUsed = table.Column<int>(type: "integer", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    Branch = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StopRequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StopRequestedBy = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    StoppedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StopReason = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    StopDetail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReportMessageId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_runs_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_agent_runs_AgentPk_State",
                table: "agent_runs",
                columns: new[] { "AgentPk", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_agent_runs_WorkspaceId_StartedAt",
                table: "agent_runs",
                columns: new[] { "WorkspaceId", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_runs");

            migrationBuilder.DropColumn(
                name: "ParkClaimId",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ParkNoticeId",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ParkThreadId",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ParkedAt",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ParkedBy",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "WaitingOn",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "WaitingReason",
                table: "work_items");
        }
    }
}
