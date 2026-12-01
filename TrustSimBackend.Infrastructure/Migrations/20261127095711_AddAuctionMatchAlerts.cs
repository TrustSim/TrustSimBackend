using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustSimBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAuctionMatchAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "auction_alert_deliveries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    matched_preference_id = table.Column<Guid>(type: "uuid", nullable: true),
                    notification_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    delivered_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    next_attempt_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    lease_token = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_until_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_alert_deliveries", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_alert_deliveries_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_auction_alert_deliveries_notifications_notification_id",
                        column: x => x.notification_id,
                        principalTable: "notifications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_auction_alert_deliveries_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "auction_alert_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    due_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    cursor = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_alert_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_alert_events_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "auction_alert_preferences",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    auction_type = table.Column<int>(type: "integer", nullable: true),
                    carrier_id = table.Column<Guid>(type: "uuid", nullable: true),
                    category_id = table.Column<Guid>(type: "uuid", nullable: true),
                    min_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    max_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_alert_preferences", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_alert_preferences_sim_carriers_carrier_id",
                        column: x => x.carrier_id,
                        principalTable: "sim_carriers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auction_alert_preferences_sim_categories_category_id",
                        column: x => x.category_id,
                        principalTable: "sim_categories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auction_alert_preferences_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_deliveries_auction_id_user_id_kind",
                table: "auction_alert_deliveries",
                columns: new[] { "auction_id", "user_id", "kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_deliveries_notification_id",
                table: "auction_alert_deliveries",
                column: "notification_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_deliveries_status_next_attempt_at_utc",
                table: "auction_alert_deliveries",
                columns: new[] { "status", "next_attempt_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_deliveries_user_id_created_at",
                table: "auction_alert_deliveries",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_events_auction_id",
                table: "auction_alert_events",
                column: "auction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_events_status_due_at_utc",
                table: "auction_alert_events",
                columns: new[] { "status", "due_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_preferences_carrier_id",
                table: "auction_alert_preferences",
                column: "carrier_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_preferences_category_id",
                table: "auction_alert_preferences",
                column: "category_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_preferences_is_enabled_carrier_id",
                table: "auction_alert_preferences",
                columns: new[] { "is_enabled", "carrier_id" });

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_preferences_is_enabled_category_id",
                table: "auction_alert_preferences",
                columns: new[] { "is_enabled", "category_id" });

            migrationBuilder.CreateIndex(
                name: "ix_auction_alert_preferences_user_id_is_enabled",
                table: "auction_alert_preferences",
                columns: new[] { "user_id", "is_enabled" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "auction_alert_deliveries");

            migrationBuilder.DropTable(
                name: "auction_alert_events");

            migrationBuilder.DropTable(
                name: "auction_alert_preferences");
        }
    }
}
