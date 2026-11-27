using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustSimBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDisputeFinancialSettlement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dispute_financial_settlements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trade_id = table.Column<Guid>(type: "uuid", nullable: false),
                    escrow_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    action = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    recipient_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recipient_wallet_id = table.Column<Guid>(type: "uuid", nullable: false),
                    escrow_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    platform_fee_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    recipient_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ledger_journal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    journal_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    settled_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    transfer_completed_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    transfer_not_completed_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispute_financial_settlements", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_dispute_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalTable: "dispute_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_escrows_escrow_id",
                        column: x => x.escrow_id,
                        principalTable: "escrows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_ledger_journals_ledger_journa",
                        column: x => x.ledger_journal_id,
                        principalTable: "ledger_journals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_trade_transactions_trade_id",
                        column: x => x.trade_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_user_account_actor_user_id",
                        column: x => x.actor_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_user_account_recipient_user_id",
                        column: x => x.recipient_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_financial_settlements_wallets_recipient_wallet_id",
                        column: x => x.recipient_wallet_id,
                        principalTable: "wallets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_actor_user_id_request_id",
                table: "dispute_financial_settlements",
                columns: new[] { "actor_user_id", "request_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_escrow_id",
                table: "dispute_financial_settlements",
                column: "escrow_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_ledger_journal_id",
                table: "dispute_financial_settlements",
                column: "ledger_journal_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_recipient_user_id",
                table: "dispute_financial_settlements",
                column: "recipient_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_recipient_wallet_id",
                table: "dispute_financial_settlements",
                column: "recipient_wallet_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_ticket_id",
                table: "dispute_financial_settlements",
                column: "ticket_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_dispute_financial_settlements_trade_id",
                table: "dispute_financial_settlements",
                column: "trade_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dispute_financial_settlements");
        }
    }
}
