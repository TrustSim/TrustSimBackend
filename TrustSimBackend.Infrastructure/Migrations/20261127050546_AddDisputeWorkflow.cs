using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustSimBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDisputeWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Refuse ambiguous legacy data rather than silently merging tickets or inventing assignees.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM dispute_tickets WHERE status IN ('OPEN','INVESTIGATING')
                        GROUP BY trade_transaction_id HAVING COUNT(*) > 1) THEN
                        RAISE EXCEPTION 'Dispute migration blocked: duplicate active tickets. Review and reconcile before retrying.';
                    END IF;
                    IF EXISTS (SELECT 1 FROM dispute_tickets WHERE status = 'INVESTIGATING') THEN
                        RAISE EXCEPTION 'Dispute migration blocked: legacy INVESTIGATING tickets need an explicit assignment/backfill policy. Review before retrying.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "ix_dispute_tickets_trade_transaction_id",
                table: "dispute_tickets");

            migrationBuilder.AlterColumn<string>(
                name: "reason",
                table: "dispute_tickets",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500);

            migrationBuilder.AlterColumn<string>(
                name: "admin_resolution_notes",
                table: "dispute_tickets",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(1000)",
                oldMaxLength: 1000,
                oldNullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "assigned_to_user_id",
                table: "dispute_tickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "category",
                table: "dispute_tickets",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "OTHER");

            migrationBuilder.AddColumn<DateTime>(
                name: "claimed_at",
                table: "dispute_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "create_request_hash",
                table: "dispute_tickets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "create_request_id",
                table: "dispute_tickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_priority",
                table: "dispute_tickets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "priority_reason",
                table: "dispute_tickets",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "resolved_at",
                table: "dispute_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "resolved_by_user_id",
                table: "dispute_tickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "review_due_at",
                table: "dispute_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "version",
                table: "dispute_tickets",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "dispute_assets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    trade_id = table.Column<Guid>(type: "uuid", nullable: false),
                    uploaded_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: true),
                    content = table.Column<byte[]>(type: "bytea", nullable: false),
                    content_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    file_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    uploaded_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispute_assets", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispute_assets_dispute_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalTable: "dispute_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_assets_trade_transactions_trade_id",
                        column: x => x.trade_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_assets_user_account_uploaded_by_user_id",
                        column: x => x.uploaded_by_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dispute_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    action = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    is_internal = table.Column<bool>(type: "boolean", nullable: false),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    from_status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    to_status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    from_assignee_id = table.Column<Guid>(type: "uuid", nullable: true),
                    to_assignee_id = table.Column<Guid>(type: "uuid", nullable: true),
                    old_review_due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    new_review_due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    ticket_version = table.Column<long>(type: "bigint", nullable: false),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispute_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispute_events_dispute_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalTable: "dispute_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_events_user_account_actor_user_id",
                        column: x => x.actor_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "dispute_outbox_messages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    payload_json = table.Column<string>(type: "text", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    available_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    processed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    lease_until_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    manual_recovery_required = table.Column<bool>(type: "boolean", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispute_outbox_messages", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispute_outbox_messages_dispute_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalTable: "dispute_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "trade_dispute_holds",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    trade_id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    held_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    released_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    released_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    release_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    transfer_seconds_remaining = table.Column<double>(type: "double precision", nullable: true),
                    liquidation_seconds_remaining = table.Column<double>(type: "double precision", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trade_dispute_holds", x => x.id);
                    table.ForeignKey(
                        name: "fk_trade_dispute_holds_dispute_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalTable: "dispute_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_trade_dispute_holds_trade_transactions_trade_id",
                        column: x => x.trade_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_active_trade",
                table: "dispute_tickets",
                column: "trade_transaction_id",
                unique: true,
                filter: "status IN ('OPEN', 'INVESTIGATING')");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_assigned_to_user_id",
                table: "dispute_tickets",
                column: "assigned_to_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_complainant_id_create_request_id",
                table: "dispute_tickets",
                columns: new[] { "complainant_id", "create_request_id" },
                unique: true,
                filter: "create_request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_status_assigned_to_user_id_review_due_at",
                table: "dispute_tickets",
                columns: new[] { "status", "assigned_to_user_id", "review_due_at" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_status_is_priority_created_date_id",
                table: "dispute_tickets",
                columns: new[] { "status", "is_priority", "created_date", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_assets_ticket_id_expires_at_utc",
                table: "dispute_assets",
                columns: new[] { "ticket_id", "expires_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_assets_ticket_id_uploaded_at_utc",
                table: "dispute_assets",
                columns: new[] { "ticket_id", "uploaded_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_assets_trade_id",
                table: "dispute_assets",
                column: "trade_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_assets_uploaded_by_user_id_uploaded_at_utc",
                table: "dispute_assets",
                columns: new[] { "uploaded_by_user_id", "uploaded_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_events_actor_user_id",
                table: "dispute_events",
                column: "actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_events_ticket_id_actor_user_id_action_request_id",
                table: "dispute_events",
                columns: new[] { "ticket_id", "actor_user_id", "action", "request_id" },
                unique: true,
                filter: "request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_events_ticket_id_occurred_at_utc_id",
                table: "dispute_events",
                columns: new[] { "ticket_id", "occurred_at_utc", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_outbox_messages_processed_at_utc_manual_recovery_re",
                table: "dispute_outbox_messages",
                columns: new[] { "processed_at_utc", "manual_recovery_required", "available_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_outbox_messages_ticket_id",
                table: "dispute_outbox_messages",
                column: "ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_trade_dispute_holds_ticket_id",
                table: "trade_dispute_holds",
                column: "ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_trade_dispute_holds_trade_id",
                table: "trade_dispute_holds",
                column: "trade_id",
                unique: true,
                filter: "released_at_utc IS NULL");

            migrationBuilder.Sql("""
                UPDATE dispute_tickets SET resolved_by_user_id = resolved_by_admin_id
                WHERE resolved_by_admin_id IS NOT NULL;
                INSERT INTO trade_dispute_holds
                    (id, trade_id, ticket_id, version, held_at_utc, transfer_seconds_remaining, liquidation_seconds_remaining, is_active)
                SELECT gen_random_uuid(), t.id, d.id, 1, NOW(),
                    CASE WHEN t.transfer_deadline IS NULL THEN NULL ELSE GREATEST(3600, EXTRACT(EPOCH FROM t.transfer_deadline - NOW())) END,
                    CASE WHEN t.liquidation_deadline IS NULL THEN NULL ELSE GREATEST(3600, EXTRACT(EPOCH FROM t.liquidation_deadline - NOW())) END, TRUE
                FROM dispute_tickets d JOIN trade_transactions t ON t.id = d.trade_transaction_id
                WHERE d.status IN ('OPEN', 'INVESTIGATING') AND t.trade_transaction_status = 'PendingTransfer';
                """);

            migrationBuilder.AddForeignKey(
                name: "fk_dispute_tickets_user_account_assigned_to_user_id",
                table: "dispute_tickets",
                column: "assigned_to_user_id",
                principalTable: "user_account",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_dispute_tickets_user_account_assigned_to_user_id",
                table: "dispute_tickets");

            migrationBuilder.DropTable(
                name: "dispute_assets");

            migrationBuilder.DropTable(
                name: "dispute_events");

            migrationBuilder.DropTable(
                name: "dispute_outbox_messages");

            migrationBuilder.DropTable(
                name: "trade_dispute_holds");

            migrationBuilder.DropIndex(
                name: "ix_dispute_active_trade",
                table: "dispute_tickets");

            migrationBuilder.DropIndex(
                name: "ix_dispute_tickets_assigned_to_user_id",
                table: "dispute_tickets");

            migrationBuilder.DropIndex(
                name: "ix_dispute_tickets_complainant_id_create_request_id",
                table: "dispute_tickets");

            migrationBuilder.DropIndex(
                name: "ix_dispute_tickets_status_assigned_to_user_id_review_due_at",
                table: "dispute_tickets");

            migrationBuilder.DropIndex(
                name: "ix_dispute_tickets_status_is_priority_created_date_id",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "assigned_to_user_id",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "category",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "claimed_at",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "create_request_hash",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "create_request_id",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "is_priority",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "priority_reason",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "resolved_at",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "resolved_by_user_id",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "review_due_at",
                table: "dispute_tickets");

            migrationBuilder.DropColumn(
                name: "version",
                table: "dispute_tickets");

            migrationBuilder.AlterColumn<string>(
                name: "reason",
                table: "dispute_tickets",
                type: "character varying(500)",
                maxLength: 500,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(1000)",
                oldMaxLength: 1000);

            migrationBuilder.AlterColumn<string>(
                name: "admin_resolution_notes",
                table: "dispute_tickets",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(2000)",
                oldMaxLength: 2000,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_trade_transaction_id",
                table: "dispute_tickets",
                column: "trade_transaction_id");
        }
    }
}
