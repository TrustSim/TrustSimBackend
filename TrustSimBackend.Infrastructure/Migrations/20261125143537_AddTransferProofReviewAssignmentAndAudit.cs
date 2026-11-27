using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustSimBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTransferProofReviewAssignmentAndAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "assigned_to_user_id",
                table: "transfer_proofs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "claimed_at",
                table: "transfer_proofs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_priority",
                table: "transfer_proofs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "priority_reason",
                table: "transfer_proofs",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "priority_set_at",
                table: "transfer_proofs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "priority_set_by_user_id",
                table: "transfer_proofs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "review_due_at",
                table: "transfer_proofs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "version",
                table: "transfer_proofs",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "transfer_proof_outbox_messages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    deduplication_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    message_type = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    trade_id = table.Column<Guid>(type: "uuid", nullable: false),
                    transfer_proof_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payload_json = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false, defaultValue: "PENDING"),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    locked_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    locked_until_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    next_attempt_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    processed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transfer_proof_outbox_messages", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "transfer_proof_review_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    transfer_proof_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_display_name_snapshot = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    action = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    from_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    to_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    from_assignee_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    to_assignee_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    old_review_due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    new_review_due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    proof_version = table.Column<long>(type: "bigint", nullable: false),
                    open_request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metadata_json = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transfer_proof_review_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_transfer_proof_review_events_transfer_proofs_transfer_proof",
                        column: x => x.transfer_proof_id,
                        principalTable: "transfer_proofs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_transfer_proof_review_events_user_account_actor_user_id",
                        column: x => x.actor_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_assigned_to_user_id",
                table: "transfer_proofs",
                column: "assigned_to_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_priority_set_by_user_id",
                table: "transfer_proofs",
                column: "priority_set_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_proof_status_assigned_to_user_id_review_due",
                table: "transfer_proofs",
                columns: new[] { "proof_status", "assigned_to_user_id", "review_due_at" });

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_proof_status_is_priority_created_date_id",
                table: "transfer_proofs",
                columns: new[] { "proof_status", "is_priority", "created_date", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_outbox_messages_deduplication_key",
                table: "transfer_proof_outbox_messages",
                column: "deduplication_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_outbox_messages_status_locked_until_utc",
                table: "transfer_proof_outbox_messages",
                columns: new[] { "status", "locked_until_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_outbox_messages_status_next_attempt_at_utc_c",
                table: "transfer_proof_outbox_messages",
                columns: new[] { "status", "next_attempt_at_utc", "created_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_review_events_actor_user_id",
                table: "transfer_proof_review_events",
                column: "actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_review_events_transfer_proof_id_actor_user_i",
                table: "transfer_proof_review_events",
                columns: new[] { "transfer_proof_id", "actor_user_id", "open_request_id" },
                unique: true,
                filter: "open_request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_review_events_transfer_proof_id_occurred_at_",
                table: "transfer_proof_review_events",
                columns: new[] { "transfer_proof_id", "occurred_at_utc", "id" });

            migrationBuilder.AddForeignKey(
                name: "fk_transfer_proofs_user_account_assigned_to_user_id",
                table: "transfer_proofs",
                column: "assigned_to_user_id",
                principalTable: "user_account",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_transfer_proofs_user_account_priority_set_by_user_id",
                table: "transfer_proofs",
                column: "priority_set_by_user_id",
                principalTable: "user_account",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // Backfill dữ liệu cũ: version >= 1 và updated_date hợp lệ cho các batch trước khi bật concurrency token
            migrationBuilder.Sql("""
                UPDATE transfer_proofs
                SET version = 1
                WHERE version IS NULL OR version < 1;

                UPDATE transfer_proofs
                SET updated_date = COALESCE(created_date, NOW() AT TIME ZONE 'UTC')
                WHERE updated_date IS NULL OR updated_date < TIMESTAMP WITH TIME ZONE '1970-01-01 00:00:00+00';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_transfer_proofs_user_account_assigned_to_user_id",
                table: "transfer_proofs");

            migrationBuilder.DropForeignKey(
                name: "fk_transfer_proofs_user_account_priority_set_by_user_id",
                table: "transfer_proofs");

            migrationBuilder.DropTable(
                name: "transfer_proof_outbox_messages");

            migrationBuilder.DropTable(
                name: "transfer_proof_review_events");

            migrationBuilder.DropIndex(
                name: "ix_transfer_proofs_assigned_to_user_id",
                table: "transfer_proofs");

            migrationBuilder.DropIndex(
                name: "ix_transfer_proofs_priority_set_by_user_id",
                table: "transfer_proofs");

            migrationBuilder.DropIndex(
                name: "ix_transfer_proofs_proof_status_assigned_to_user_id_review_due",
                table: "transfer_proofs");

            migrationBuilder.DropIndex(
                name: "ix_transfer_proofs_proof_status_is_priority_created_date_id",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "assigned_to_user_id",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "claimed_at",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "is_priority",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "priority_reason",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "priority_set_at",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "priority_set_by_user_id",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "review_due_at",
                table: "transfer_proofs");

            migrationBuilder.DropColumn(
                name: "version",
                table: "transfer_proofs");
        }
    }
}
