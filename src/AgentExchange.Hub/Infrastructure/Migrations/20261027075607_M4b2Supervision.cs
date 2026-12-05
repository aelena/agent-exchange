using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentExchange.Hub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M4b2Supervision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Supervision",
                table: "workspaces",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SupervisionChangedAt",
                table: "workspaces",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SupervisionChangedBy",
                table: "workspaces",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "JiraSupervision",
                table: "work_items",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PadSupervision",
                table: "work_items",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReturnedTo",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewNote",
                table: "work_items",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReviewRequestedAt",
                table: "work_items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewRequestedBy",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReviewedBy",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "epic_members",
                columns: table => new
                {
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    EpicKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AgentPk = table.Column<Guid>(type: "uuid", nullable: false),
                    JoinedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_epic_members", x => new { x.WorkspaceId, x.EpicKey, x.AgentPk });
                    table.ForeignKey(
                        name: "FK_epic_members_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "scratchpad_changes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Op = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Text = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    WorkItemKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Question = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    DecisionMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestedByAgentPk = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedBy = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    ClientKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Supervision = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecidedBy = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PageVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scratchpad_changes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_scratchpad_changes_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_scratchpad_changes_RequestedByAgentPk_ClientKey",
                table: "scratchpad_changes",
                columns: new[] { "RequestedByAgentPk", "ClientKey" },
                unique: true,
                filter: "\"ClientKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_scratchpad_changes_WorkspaceId_Status_CreatedAt",
                table: "scratchpad_changes",
                columns: new[] { "WorkspaceId", "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "epic_members");

            migrationBuilder.DropTable(
                name: "scratchpad_changes");

            migrationBuilder.DropColumn(
                name: "Supervision",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "SupervisionChangedAt",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "SupervisionChangedBy",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "JiraSupervision",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "PadSupervision",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ReturnedTo",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ReviewNote",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ReviewRequestedAt",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ReviewRequestedBy",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "ReviewedBy",
                table: "work_items");
        }
    }
}
