using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentExchange.Hub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class M4bWorkModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "Problems",
                table: "workspace_sources",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CompletedAt",
                table: "work_items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CompletedByAgentId",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CompletionMessageId",
                table: "work_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "InScratchpadPlan",
                table: "work_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string[]>(
                name: "JiraDependsOn",
                table: "work_items",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "JiraEpicKey",
                table: "work_items",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "JiraRank",
                table: "work_items",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "JiraRoles",
                table: "work_items",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "PadAgentId",
                table: "work_items",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "PadDependsOn",
                table: "work_items",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "PadEpicKey",
                table: "work_items",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PadRank",
                table: "work_items",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "PadRoles",
                table: "work_items",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "StatusCategory",
                table: "work_items",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "decisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    MessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    Subject = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Text = table.Column<string>(type: "text", nullable: false),
                    DecidedByAgentId = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    With = table.Column<string[]>(type: "text[]", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_decisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_decisions_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_decisions_MessageId",
                table: "decisions",
                column: "MessageId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_decisions_WorkspaceId_CreatedAt",
                table: "decisions",
                columns: new[] { "WorkspaceId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "decisions");

            migrationBuilder.DropColumn(
                name: "Problems",
                table: "workspace_sources");

            migrationBuilder.DropColumn(
                name: "CompletedAt",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "CompletedByAgentId",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "CompletionMessageId",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "InScratchpadPlan",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "JiraDependsOn",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "JiraEpicKey",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "JiraRank",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "JiraRoles",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "PadAgentId",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "PadDependsOn",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "PadEpicKey",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "PadRank",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "PadRoles",
                table: "work_items");

            migrationBuilder.DropColumn(
                name: "StatusCategory",
                table: "work_items");
        }
    }
}
