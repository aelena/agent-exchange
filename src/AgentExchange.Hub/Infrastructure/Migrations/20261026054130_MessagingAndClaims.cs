using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentExchange.Hub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MessagingAndClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "message_ordinal_seq");

            migrationBuilder.CreateTable(
                name: "claims",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Scope = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    OwnerAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    FencingToken = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    TtlSeconds = table.Column<int>(type: "integer", nullable: false),
                    AcquiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_claims", x => x.Id);
                    table.ForeignKey(
                        name: "FK_claims_agent_sessions_OwnerSessionId",
                        column: x => x.OwnerSessionId,
                        principalTable: "agent_sessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_claims_runtime_agents_OwnerAgentId",
                        column: x => x.OwnerAgentId,
                        principalTable: "runtime_agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_claims_work_items_WorkItemId",
                        column: x => x.WorkItemId,
                        principalTable: "work_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "idempotency_records",
                columns: table => new
                {
                    RuntimeAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResponseJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_idempotency_records", x => new { x.RuntimeAgentId, x.Operation, x.Key });
                    table.ForeignKey(
                        name: "FK_idempotency_records_runtime_agents_RuntimeAgentId",
                        column: x => x.RuntimeAgentId,
                        principalTable: "runtime_agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "message_threads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Subject = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    WorkItemKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedByAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastMessageAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    MessageCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_threads", x => x.Id);
                    table.ForeignKey(
                        name: "FK_message_threads_runtime_agents_CreatedByAgentId",
                        column: x => x.CreatedByAgentId,
                        principalTable: "runtime_agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_message_threads_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "messages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    Type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    SenderAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    SenderSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SenderNodeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    WorkItemKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    InReplyToId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_messages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_messages_agent_sessions_SenderSessionId",
                        column: x => x.SenderSessionId,
                        principalTable: "agent_sessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_message_threads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "message_threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_messages_messages_InReplyToId",
                        column: x => x.InReplyToId,
                        principalTable: "messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_runtime_agents_SenderAgentId",
                        column: x => x.SenderAgentId,
                        principalTable: "runtime_agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "thread_participants",
                columns: table => new
                {
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuntimeAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    JoinedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_thread_participants", x => new { x.ThreadId, x.RuntimeAgentId });
                    table.ForeignKey(
                        name: "FK_thread_participants_message_threads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "message_threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_thread_participants_runtime_agents_RuntimeAgentId",
                        column: x => x.RuntimeAgentId,
                        principalTable: "runtime_agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "message_recipients",
                columns: table => new
                {
                    MessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_recipients", x => new { x.MessageId, x.RecipientAgentId });
                    table.ForeignKey(
                        name: "FK_message_recipients_messages_MessageId",
                        column: x => x.MessageId,
                        principalTable: "messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_message_recipients_runtime_agents_RecipientAgentId",
                        column: x => x.RecipientAgentId,
                        principalTable: "runtime_agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_claims_OwnerAgentId",
                table: "claims",
                column: "OwnerAgentId");

            migrationBuilder.CreateIndex(
                name: "IX_claims_OwnerSessionId",
                table: "claims",
                column: "OwnerSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_claims_WorkspaceId_State",
                table: "claims",
                columns: new[] { "WorkspaceId", "State" });

            migrationBuilder.CreateIndex(
                name: "ux_claims_active_work_item_scope",
                table: "claims",
                columns: new[] { "WorkItemId", "Scope" },
                unique: true,
                filter: "\"State\" = 'active'");

            migrationBuilder.CreateIndex(
                name: "IX_idempotency_records_CreatedAt",
                table: "idempotency_records",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_message_recipients_RecipientAgentId_Ordinal",
                table: "message_recipients",
                columns: new[] { "RecipientAgentId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_message_threads_CreatedByAgentId",
                table: "message_threads",
                column: "CreatedByAgentId");

            migrationBuilder.CreateIndex(
                name: "IX_message_threads_WorkspaceId_WorkItemKey_LastMessageAt",
                table: "message_threads",
                columns: new[] { "WorkspaceId", "WorkItemKey", "LastMessageAt" });

            migrationBuilder.CreateIndex(
                name: "IX_messages_InReplyToId",
                table: "messages",
                column: "InReplyToId");

            migrationBuilder.CreateIndex(
                name: "IX_messages_Ordinal",
                table: "messages",
                column: "Ordinal",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_SenderAgentId",
                table: "messages",
                column: "SenderAgentId");

            migrationBuilder.CreateIndex(
                name: "IX_messages_SenderSessionId",
                table: "messages",
                column: "SenderSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_messages_ThreadId_Ordinal",
                table: "messages",
                columns: new[] { "ThreadId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_messages_WorkspaceId",
                table: "messages",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_thread_participants_RuntimeAgentId",
                table: "thread_participants",
                column: "RuntimeAgentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "claims");

            migrationBuilder.DropTable(
                name: "idempotency_records");

            migrationBuilder.DropTable(
                name: "message_recipients");

            migrationBuilder.DropTable(
                name: "thread_participants");

            migrationBuilder.DropTable(
                name: "messages");

            migrationBuilder.DropTable(
                name: "message_threads");

            migrationBuilder.DropSequence(
                name: "message_ordinal_seq");
        }
    }
}
