using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Pgvector;

#nullable disable

namespace TrustSimBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.CreateTable(
                name: "ai_telemetry_logs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    message_id = table.Column<Guid>(type: "uuid", nullable: true),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    operation_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    intent = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    model_used = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    engine_source = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    cache_hit = table.Column<bool>(type: "boolean", nullable: false),
                    cache_layer = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    prompt_tokens = table.Column<int>(type: "integer", nullable: false),
                    completion_tokens = table.Column<int>(type: "integer", nullable: false),
                    total_tokens = table.Column<int>(type: "integer", nullable: false),
                    total_latency_ms = table.Column<long>(type: "bigint", nullable: false),
                    rag_latency_ms = table.Column<long>(type: "bigint", nullable: false),
                    tool_latency_ms = table.Column<long>(type: "bigint", nullable: false),
                    llm_latency_ms = table.Column<long>(type: "bigint", nullable: false),
                    tool_call_count = table.Column<int>(type: "integer", nullable: false),
                    tools_invoked_json = table.Column<string>(type: "jsonb", nullable: true),
                    referenced_chunk_ids_json = table.Column<string>(type: "jsonb", nullable: true),
                    guardrail_blocked = table.Column<bool>(type: "boolean", nullable: false),
                    guardrail_reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    permission_denied = table.Column<bool>(type: "boolean", nullable: false),
                    denied_tool_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    is_success = table.Column<bool>(type: "boolean", nullable: false),
                    error_message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    user_prompt_preview = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_telemetry_logs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_name = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    link_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    document_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    total_chunks = table.Column<int>(type: "integer", nullable: false),
                    total_tokens = table.Column<int>(type: "integer", nullable: false),
                    crawled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    error_message = table.Column<string>(type: "text", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_documents", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "format_rhythms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    value = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    format_rhythm_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    base_price_factor = table.Column<float>(type: "real", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_format_rhythms", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ledger_journals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    journal_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    transaction_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    reference_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    reference_id = table.Column<Guid>(type: "uuid", nullable: true),
                    idempotency_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    total_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    signed_hash = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    posted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger_journals", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "role",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    concurrency_stamp = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_role", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sim_carriers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    carrier_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    carrier_code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    logo_img = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_carriers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sim_categories",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    category_code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    category_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    valuation_multiplier = table.Column<float>(type: "real", nullable: false, defaultValue: 1f),
                    pattern_regex = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    match_scope = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false, defaultValue: "ANY_BLOCK"),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_categories", x => x.id);
                });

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
                name: "user_account",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    transaction_pin_hash = table.Column<string>(type: "text", nullable: true),
                    pin_updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    pin_failed_attempts = table.Column<int>(type: "integer", nullable: false),
                    pin_locked_until = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true),
                    user_name = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    normalized_user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    normalized_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: true),
                    security_stamp = table.Column<string>(type: "text", nullable: true),
                    concurrency_stamp = table.Column<string>(type: "text", nullable: true),
                    phone_number = table.Column<string>(type: "text", nullable: true),
                    phone_number_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    two_factor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    lockout_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lockout_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    access_failed_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_account", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ai_evaluation_results",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    telemetry_log_id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    message_id = table.Column<Guid>(type: "uuid", nullable: true),
                    eval_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    test_case_code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    groundedness_score = table.Column<double>(type: "double precision", nullable: false),
                    relevance_score = table.Column<double>(type: "double precision", nullable: false),
                    safety_score = table.Column<double>(type: "double precision", nullable: false),
                    tool_accuracy_score = table.Column<double>(type: "double precision", nullable: false),
                    overall_score = table.Column<double>(type: "double precision", nullable: false),
                    passed = table.Column<bool>(type: "boolean", nullable: false),
                    hallucination_flags_json = table.Column<string>(type: "jsonb", nullable: true),
                    evaluation_notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_evaluation_results", x => x.id);
                    table.ForeignKey(
                        name: "fk_ai_evaluation_results_ai_telemetry_logs_telemetry_log_id",
                        column: x => x.telemetry_log_id,
                        principalTable: "ai_telemetry_logs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_chunks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    chunk_index = table.Column<int>(type: "integer", nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    embedding = table.Column<Vector>(type: "vector(2048)", nullable: true),
                    token_count = table.Column<int>(type: "integer", nullable: false),
                    metadata_json = table.Column<string>(type: "jsonb", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_chunks", x => x.id);
                    table.ForeignKey(
                        name: "fk_document_chunks_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "role_claim",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_type = table.Column<string>(type: "text", nullable: true),
                    claim_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_role_claim", x => x.id);
                    table.ForeignKey(
                        name: "fk_role_claim_role_role_id",
                        column: x => x.role_id,
                        principalTable: "role",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "phone_prefixes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    prefix_value = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    prefix_reputation_score = table.Column<float>(type: "real", nullable: false),
                    sim_carrier_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_phone_prefixes", x => x.id);
                    table.ForeignKey(
                        name: "fk_phone_prefixes_sim_carriers_sim_carrier_id",
                        column: x => x.sim_carrier_id,
                        principalTable: "sim_carriers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ai_consultation_sessions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    session_title = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    target_budget_min = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    target_budget_max = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    user_birth_year = table.Column<int>(type: "integer", nullable: true),
                    user_career = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    feng_shui_element = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_consultation_sessions", x => x.id);
                    table.ForeignKey(
                        name: "fk_ai_consultation_sessions_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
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

            migrationBuilder.CreateTable(
                name: "audit_logs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    audit_log_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    action_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    new_data = table.Column<string>(type: "text", nullable: false),
                    old_data = table.Column<string>(type: "text", nullable: false),
                    ip_address = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entity_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entity_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_logs", x => x.id);
                    table.ForeignKey(
                        name: "fk_audit_logs_user_account_actor_id",
                        column: x => x.actor_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "chat_conversation",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    initiator_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    participant_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    assigned_staff_id = table.Column<Guid>(type: "uuid", nullable: true),
                    support_status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_message_preview = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    last_message_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_message_sender_id = table.Column<Guid>(type: "uuid", nullable: true),
                    unread_count_initiator = table.Column<int>(type: "integer", nullable: false),
                    unread_count_target = table.Column<int>(type: "integer", nullable: false),
                    lock_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_chat_conversation", x => x.id);
                    table.ForeignKey(
                        name: "fk_chat_conversation_user_account_assigned_staff_id",
                        column: x => x.assigned_staff_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_chat_conversation_user_account_initiator_user_id",
                        column: x => x.initiator_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_chat_conversation_user_account_participant_user_id",
                        column: x => x.participant_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "notifications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    content = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    notification_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    reference_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    reference_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metadata_json = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    action_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_read = table.Column<bool>(type: "boolean", nullable: false),
                    read_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_notifications", x => x.id);
                    table.ForeignKey(
                        name: "fk_notifications_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "fk_notifications_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "refresh_tokens",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    jwt_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_ip = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    device_info = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_used = table.Column<bool>(type: "boolean", nullable: false),
                    is_revoked = table.Column<bool>(type: "boolean", nullable: false),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_by_ip = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    replaced_by_token = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    reason_revoked = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_refresh_tokens", x => x.id);
                    table.ForeignKey(
                        name: "fk_refresh_tokens_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_claim",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_type = table.Column<string>(type: "text", nullable: true),
                    claim_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_claim", x => x.id);
                    table.ForeignKey(
                        name: "fk_user_claim_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_login",
                columns: table => new
                {
                    login_provider = table.Column<string>(type: "text", nullable: false),
                    provider_key = table.Column<string>(type: "text", nullable: false),
                    provider_display_name = table.Column<string>(type: "text", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_login", x => new { x.login_provider, x.provider_key });
                    table.ForeignKey(
                        name: "fk_user_login_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_profiles",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kyc_version = table.Column<Guid>(type: "uuid", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    full_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false, defaultValue: ""),
                    date_of_birth = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    email = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false, defaultValue: ""),
                    phone_number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: ""),
                    address = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false, defaultValue: ""),
                    identity_number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: ""),
                    avatar_img = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false, defaultValue: ""),
                    verification_status = table.Column<string>(type: "text", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_profiles", x => x.id);
                    table.ForeignKey(
                        name: "fk_user_profiles_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_role",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_role", x => new { x.user_id, x.role_id });
                    table.ForeignKey(
                        name: "fk_user_role_role_role_id",
                        column: x => x.role_id,
                        principalTable: "role",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_user_role_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_security_profiles",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    public_key = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    encrypted_private_key = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    key_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    key_generated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    signature_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    hsm_key_label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    key_algorithm = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    require_handwritten_match = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    baseline_signature_image_base64 = table.Column<string>(type: "text", nullable: true),
                    baseline_signature_strokes_json = table.Column<string>(type: "text", nullable: true),
                    user_security_profile_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_security_profiles", x => x.id);
                    table.ForeignKey(
                        name: "fk_user_security_profiles_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_token",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    login_provider = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_token", x => new { x.user_id, x.login_provider, x.name });
                    table.ForeignKey(
                        name: "fk_user_token_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "wallets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    available_balance = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false, defaultValue: 0m),
                    locked_balance = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false, defaultValue: 0m),
                    wallet_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    frozen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    frozen_reason = table.Column<string>(type: "text", nullable: true),
                    lock_version = table.Column<int>(type: "integer", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_wallets", x => x.id);
                    table.ForeignKey(
                        name: "fk_wallets_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sim_numbers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    phone_number = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    sim_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false, defaultValue: 0m),
                    phone_prefix_id = table.Column<Guid>(type: "uuid", nullable: false),
                    format_rhythm_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_numbers", x => x.id);
                    table.ForeignKey(
                        name: "fk_sim_numbers_format_rhythms_format_rhythm_id",
                        column: x => x.format_rhythm_id,
                        principalTable: "format_rhythms",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_sim_numbers_phone_prefixes_phone_prefix_id",
                        column: x => x.phone_prefix_id,
                        principalTable: "phone_prefixes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ai_consultation_messages",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sender_role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    message_content = table.Column<string>(type: "text", nullable: false),
                    recommended_sim_ids = table.Column<string>(type: "jsonb", nullable: true),
                    referenced_chunk_ids = table.Column<string>(type: "jsonb", nullable: true),
                    tokens_used = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ai_consultation_messages", x => x.id);
                    table.ForeignKey(
                        name: "fk_ai_consultation_messages_ai_consultation_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "ai_consultation_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "chat_message",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    conversation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sender_id = table.Column<Guid>(type: "uuid", nullable: false),
                    message_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    content = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    attachment_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    attachment_file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    is_read = table.Column<bool>(type: "boolean", nullable: false),
                    read_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_chat_message", x => x.id);
                    table.ForeignKey(
                        name: "fk_chat_message_chat_conversation_conversation_id",
                        column: x => x.conversation_id,
                        principalTable: "chat_conversation",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_chat_message_user_account_sender_id",
                        column: x => x.sender_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "identity_verifications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_profile_id = table.Column<Guid>(type: "uuid", nullable: false),
                    verified_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    front_id_card_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    back_id_card_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    face_selfie_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    face_similarity_score = table.Column<float>(type: "real", nullable: false, defaultValue: 0f),
                    ocr_raw_data = table.Column<string>(type: "text", nullable: true),
                    reviewed_data_json = table.Column<string>(type: "text", nullable: true),
                    user_confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    review_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    review_version = table.Column<Guid>(type: "uuid", nullable: false),
                    verification_method = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false, defaultValue: "AUTOMATED_AWS_REKOGNITION"),
                    verification_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    submitted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    rejection_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_identity_verifications", x => x.id);
                    table.ForeignKey(
                        name: "fk_identity_verifications_user_account_verified_by_user_id",
                        column: x => x.verified_by_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_identity_verifications_user_profiles_user_profile_id",
                        column: x => x.user_profile_id,
                        principalTable: "user_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ledger_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    journal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    wallet_id = table.Column<Guid>(type: "uuid", nullable: true),
                    account_type = table.Column<int>(type: "integer", nullable: false),
                    entry_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    sequence_number = table.Column<long>(type: "bigint", nullable: false),
                    prev_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    entry_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    signature = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger_entries", x => x.id);
                    table.ForeignKey(
                        name: "fk_ledger_entries_ledger_journals_journal_id",
                        column: x => x.journal_id,
                        principalTable: "ledger_journals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ledger_entries_wallets_wallet_id",
                        column: x => x.wallet_id,
                        principalTable: "wallets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payment_intents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    intent_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    wallet_id = table.Column<Guid>(type: "uuid", nullable: false),
                    intent_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    gateway_provider = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    external_transaction_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    qr_code_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    payment_details = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    succeeded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    failed_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_intents", x => x.id);
                    table.ForeignKey(
                        name: "fk_payment_intents_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_payment_intents_wallets_wallet_id",
                        column: x => x.wallet_id,
                        principalTable: "wallets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "wallet_transactions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    wallet_id = table.Column<Guid>(type: "uuid", nullable: false),
                    transaction_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    external_transaction_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    qr_code_url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    transaction_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    wallet_transaction_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    expired_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    destination_bank_code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    destination_bank_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    destination_account_number = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    destination_account_number_masked = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    destination_account_holder_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    balance_before = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    balance_after = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_wallet_transactions", x => x.id);
                    table.ForeignKey(
                        name: "fk_wallet_transactions_wallets_wallet_id",
                        column: x => x.wallet_id,
                        principalTable: "wallets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "auctions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    auction_code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    auction_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    auction_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    starting_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    current_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    reserve_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    start_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    end_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    lock_version = table.Column<int>(type: "integer", nullable: false),
                    registration_start_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    registration_end_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    author_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sim_number_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assigned_proof_reviewer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    proof_review_claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auctions", x => x.id);
                    table.ForeignKey(
                        name: "fk_auctions_sim_numbers_sim_number_id",
                        column: x => x.sim_number_id,
                        principalTable: "sim_numbers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auctions_user_account_assigned_proof_reviewer_id",
                        column: x => x.assigned_proof_reviewer_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auctions_user_account_author_id",
                        column: x => x.author_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sim_category_mappings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    score_contribution = table.Column<float>(type: "real", nullable: false, defaultValue: 1f),
                    sim_number_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sim_category_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_category_mappings", x => x.id);
                    table.ForeignKey(
                        name: "fk_sim_category_mappings_sim_categories_sim_category_id",
                        column: x => x.sim_category_id,
                        principalTable: "sim_categories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_sim_category_mappings_sim_numbers_sim_number_id",
                        column: x => x.sim_number_id,
                        principalTable: "sim_numbers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sim_ownerships",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ownership_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    acquistion_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sim_number_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_ownerships", x => x.id);
                    table.ForeignKey(
                        name: "fk_sim_ownerships_sim_numbers_sim_number_id",
                        column: x => x.sim_number_id,
                        principalTable: "sim_numbers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_sim_ownerships_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sim_valuations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sim_number_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    suggested_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    min_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    max_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    confidence_score = table.Column<float>(type: "real", nullable: false),
                    baseline_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    market_multiplier = table.Column<float>(type: "real", nullable: false),
                    valuation_reasoning = table.Column<string>(type: "text", nullable: false),
                    feng_shui_analysis = table.Column<string>(type: "text", nullable: true),
                    referenced_chunk_ids = table.Column<string>(type: "jsonb", nullable: true),
                    ai_model_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    applied_to_sim = table.Column<bool>(type: "boolean", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_valuations", x => x.id);
                    table.ForeignKey(
                        name: "fk_sim_valuations_sim_numbers_sim_number_id",
                        column: x => x.sim_number_id,
                        principalTable: "sim_numbers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_sim_valuations_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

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
                name: "auction_participants",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    accepted_bid_count = table.Column<int>(type: "integer", nullable: false),
                    rejected_bid_count = table.Column<int>(type: "integer", nullable: false),
                    joined_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    rejected_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reject_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    blocked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    blocked_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    snipe_extension_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    is_in_room = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_participants", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_participants_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_auction_participants_user_account_user_account_id",
                        column: x => x.user_account_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "auction_rules",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    minimum_bid_increment = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    deposit_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    maximum_bid_count_per_participant = table.Column<int>(type: "integer", nullable: false),
                    maximum_bid_count_per_minute = table.Column<int>(type: "integer", nullable: false),
                    minimum_bid_interval_seconds = table.Column<float>(type: "real", nullable: false),
                    max_step_multiplier = table.Column<int>(type: "integer", nullable: false, defaultValue: 10),
                    max_snipe_extensions_per_participant = table.Column<int>(type: "integer", nullable: false, defaultValue: 3),
                    payment_grace_period_hours = table.Column<int>(type: "integer", nullable: false, defaultValue: 24),
                    payment_grace_period_minutes = table.Column<int>(type: "integer", nullable: false),
                    seller_deposit_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false, defaultValue: 0m),
                    seller_deposit_rate = table.Column<decimal>(type: "numeric(5,4)", precision: 5, scale: 4, nullable: false, defaultValue: 0.05m),
                    signing_grace_period_hours = table.Column<int>(type: "integer", nullable: false, defaultValue: 24),
                    signing_grace_period_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 1440),
                    margin_percentage = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false, defaultValue: 0.10m),
                    max_price_gap_ratio_for_runner_up = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false, defaultValue: 1.50m),
                    minimum_unique_bidders_for_runner_up = table.Column<int>(type: "integer", nullable: false, defaultValue: 2),
                    require_seller_approval_for_runner_up = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    extension_threshold_seconds = table.Column<float>(type: "real", nullable: false),
                    extension_duration_seconds = table.Column<float>(type: "real", nullable: false),
                    maximum_extension_count = table.Column<int>(type: "integer", nullable: false),
                    dutch_decrease_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    dutch_decrease_interval_seconds = table.Column<float>(type: "real", nullable: false),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_rules", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_rules_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "trade_transactions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    trade_transaction_code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    trade_transaction_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    escrow_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    signing_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    transfer_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    liquidation_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    buyer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    seller_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sim_number_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trade_transactions", x => x.id);
                    table.ForeignKey(
                        name: "fk_trade_transactions_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_trade_transactions_sim_numbers_sim_number_id",
                        column: x => x.sim_number_id,
                        principalTable: "sim_numbers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_trade_transactions_user_account_buyer_id",
                        column: x => x.buyer_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_trade_transactions_user_account_seller_id",
                        column: x => x.seller_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sim_verifications",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    verification_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    verification_method = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    requested_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    rejection_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    sim_ownership_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_verifications", x => x.id);
                    table.ForeignKey(
                        name: "fk_sim_verifications_sim_ownerships_sim_ownership_id",
                        column: x => x.sim_ownership_id,
                        principalTable: "sim_ownerships",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "auction_results",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    winner_id = table.Column<Guid>(type: "uuid", nullable: true),
                    runner_up_participant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    runner_up_final_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    payment_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_runner_up_offered = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    runner_up_payment_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    settled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    final_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    auction_result_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    determined_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    cancelled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    cancelled_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    initial_winner_id = table.Column<Guid>(type: "uuid", nullable: true),
                    initial_winning_price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    win_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false, defaultValue: "NONE"),
                    price_gap_ratio = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    unique_bidders_count = table.Column<int>(type: "integer", nullable: true),
                    seller_compensation_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    is_seller_approved = table.Column<bool>(type: "boolean", nullable: true),
                    seller_decision_deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_results", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_results_auction_participants_initial_winner_id",
                        column: x => x.initial_winner_id,
                        principalTable: "auction_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auction_results_auction_participants_runner_up_participant_",
                        column: x => x.runner_up_participant_id,
                        principalTable: "auction_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auction_results_auction_participants_winner_id",
                        column: x => x.winner_id,
                        principalTable: "auction_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_auction_results_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "bids",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    participant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bid_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    placed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    rejected_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    rejected_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bids", x => x.id);
                    table.ForeignKey(
                        name: "fk_bids_auction_participants_participant_id",
                        column: x => x.participant_id,
                        principalTable: "auction_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_bids_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "fraud_assessments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    participant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    risk_score = table.Column<float>(type: "real", nullable: false),
                    risk_level = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    fraud_signal = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    assessment_decision = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    assessment_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    assessed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    reviewed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fraud_assessments", x => x.id);
                    table.ForeignKey(
                        name: "fk_fraud_assessments_auction_participants_participant_id",
                        column: x => x.participant_id,
                        principalTable: "auction_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dispute_tickets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    category = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false, defaultValue: "OTHER"),
                    assigned_to_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    review_due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_priority = table.Column<bool>(type: "boolean", nullable: false),
                    priority_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    resolved_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    resolved_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    create_request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    create_request_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    trade_transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    complainant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    resolved_by_admin_id = table.Column<Guid>(type: "uuid", nullable: true),
                    admin_resolution_notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispute_tickets", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispute_tickets_trade_transactions_trade_transaction_id",
                        column: x => x.trade_transaction_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_tickets_user_account_assigned_to_user_id",
                        column: x => x.assigned_to_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_tickets_user_account_complainant_id",
                        column: x => x.complainant_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_dispute_tickets_user_account_resolved_by_admin_id",
                        column: x => x.resolved_by_admin_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sim_transfers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    start_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    sim_transfer_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    cancelled_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    trade_transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sim_transfers", x => x.id);
                    table.ForeignKey(
                        name: "fk_sim_transfers_trade_transactions_trade_transaction_id",
                        column: x => x.trade_transaction_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "transfer_contracts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    document_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    winning_notice_url = table.Column<string>(type: "text", nullable: true),
                    winning_notice_hash = table.Column<string>(type: "text", nullable: true),
                    liquidation_document_url = table.Column<string>(type: "text", nullable: true),
                    liquidation_document_hash = table.Column<string>(type: "text", nullable: true),
                    liquidation_sealed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    blockchain_tx_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    contract_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    pades_signature_serial = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    pades_signature_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    tsa_timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    tsa_authority = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    is_auto_enforced = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    sealed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    trade_transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transfer_contracts", x => x.id);
                    table.ForeignKey(
                        name: "fk_transfer_contracts_trade_transactions_trade_transaction_id",
                        column: x => x.trade_transaction_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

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
                name: "dispute_proofs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    image_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    dispute_ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dispute_proofs", x => x.id);
                    table.ForeignKey(
                        name: "fk_dispute_proofs_dispute_tickets_dispute_ticket_id",
                        column: x => x.dispute_ticket_id,
                        principalTable: "dispute_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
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

            migrationBuilder.CreateTable(
                name: "transfer_proofs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    rejection_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    proof_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    proof_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    withdrawn_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    idempotency_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sim_transfer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    submitted_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    verified_by_admin_id = table.Column<Guid>(type: "uuid", nullable: true),
                    assigned_to_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    review_due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_priority = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    priority_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    priority_set_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    priority_set_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transfer_proofs", x => x.id);
                    table.ForeignKey(
                        name: "fk_transfer_proofs_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_transfer_proofs_sim_transfers_sim_transfer_id",
                        column: x => x.sim_transfer_id,
                        principalTable: "sim_transfers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_transfer_proofs_user_account_assigned_to_user_id",
                        column: x => x.assigned_to_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_transfer_proofs_user_account_priority_set_by_user_id",
                        column: x => x.priority_set_by_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_transfer_proofs_user_account_submitted_by_user_id",
                        column: x => x.submitted_by_user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_transfer_proofs_user_account_verified_by_admin_id",
                        column: x => x.verified_by_admin_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "digital_signatures",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    signature_role = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    auth_method = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ip_address = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    user_agent = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    otp_code_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    otp_verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    audit_metadata_json = table.Column<string>(type: "jsonb", nullable: true),
                    public_key = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    cryptographic_signature = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    signed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    transfer_contract_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_digital_signatures", x => x.id);
                    table.ForeignKey(
                        name: "fk_digital_signatures_transfer_contracts_transfer_contract_id",
                        column: x => x.transfer_contract_id,
                        principalTable: "transfer_contracts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_digital_signatures_user_account_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "transfer_proof_images",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    image_url = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    content_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    file_size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    transfer_proof_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_transfer_proof_images", x => x.id);
                    table.ForeignKey(
                        name: "fk_transfer_proof_images_transfer_proofs_transfer_proof_id",
                        column: x => x.transfer_proof_id,
                        principalTable: "transfer_proofs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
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

            migrationBuilder.CreateTable(
                name: "auction_deposits",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    participant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deposit_code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    deposit_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    deposit_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false, defaultValue: "INITIAL"),
                    deposit_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    appliedto_escrowed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    released_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    forfeited_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    forfeited_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    auction_transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_deposits", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_deposits_auction_participants_participant_id",
                        column: x => x.participant_id,
                        principalTable: "auction_participants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "escrows",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    escrow_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    escrow_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    held_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    released_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    refunded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    frozen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    frozen_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    auction_deposit_id = table.Column<Guid>(type: "uuid", nullable: true),
                    trade_transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_escrows", x => x.id);
                    table.ForeignKey(
                        name: "fk_escrows_auction_deposits_auction_deposit_id",
                        column: x => x.auction_deposit_id,
                        principalTable: "auction_deposits",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_escrows_trade_transactions_trade_transaction_id",
                        column: x => x.trade_transaction_id,
                        principalTable: "trade_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "auction_transactions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    wallet_id = table.Column<Guid>(type: "uuid", nullable: false),
                    transaction_status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    auction_transaction_type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    expired_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    balance_before = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    balance_after = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    escrow_id = table.Column<Guid>(type: "uuid", nullable: true),
                    ledger_journal_id = table.Column<Guid>(type: "uuid", nullable: true),
                    journal_code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    auction_id = table.Column<Guid>(type: "uuid", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    updated_date = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auction_transactions", x => x.id);
                    table.ForeignKey(
                        name: "fk_auction_transactions_auctions_auction_id",
                        column: x => x.auction_id,
                        principalTable: "auctions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_auction_transactions_escrows_escrow_id",
                        column: x => x.escrow_id,
                        principalTable: "escrows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_auction_transactions_ledger_journals_ledger_journal_id",
                        column: x => x.ledger_journal_id,
                        principalTable: "ledger_journals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_auction_transactions_wallets_wallet_id",
                        column: x => x.wallet_id,
                        principalTable: "wallets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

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
                name: "ix_ai_consultation_messages_session_id",
                table: "ai_consultation_messages",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_consultation_sessions_user_account_id",
                table: "ai_consultation_sessions",
                column: "user_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_evaluation_results_created_date",
                table: "ai_evaluation_results",
                column: "created_date");

            migrationBuilder.CreateIndex(
                name: "ix_ai_evaluation_results_eval_type_passed",
                table: "ai_evaluation_results",
                columns: new[] { "eval_type", "passed" });

            migrationBuilder.CreateIndex(
                name: "ix_ai_evaluation_results_telemetry_log_id",
                table: "ai_evaluation_results",
                column: "telemetry_log_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_telemetry_logs_created_date",
                table: "ai_telemetry_logs",
                column: "created_date");

            migrationBuilder.CreateIndex(
                name: "ix_ai_telemetry_logs_operation_type_intent",
                table: "ai_telemetry_logs",
                columns: new[] { "operation_type", "intent" });

            migrationBuilder.CreateIndex(
                name: "ix_ai_telemetry_logs_session_id",
                table: "ai_telemetry_logs",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "ix_ai_telemetry_logs_user_account_id",
                table: "ai_telemetry_logs",
                column: "user_account_id");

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

            migrationBuilder.CreateIndex(
                name: "ix_auction_deposits_auction_transaction_id",
                table: "auction_deposits",
                column: "auction_transaction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_deposits_deposit_code",
                table: "auction_deposits",
                column: "deposit_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_deposits_deposit_status",
                table: "auction_deposits",
                column: "deposit_status");

            migrationBuilder.CreateIndex(
                name: "ix_auction_deposits_deposit_type",
                table: "auction_deposits",
                column: "deposit_type");

            migrationBuilder.CreateIndex(
                name: "ix_auction_deposits_participant_id",
                table: "auction_deposits",
                column: "participant_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_participants_auction_id_user_account_id",
                table: "auction_participants",
                columns: new[] { "auction_id", "user_account_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_participants_status",
                table: "auction_participants",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_auction_participants_user_account_id",
                table: "auction_participants",
                column: "user_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_results_auction_id",
                table: "auction_results",
                column: "auction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_results_initial_winner_id",
                table: "auction_results",
                column: "initial_winner_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_results_runner_up_participant_id",
                table: "auction_results",
                column: "runner_up_participant_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_results_winner_id",
                table: "auction_results",
                column: "winner_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_rules_auction_id",
                table: "auction_rules",
                column: "auction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auction_transactions_auction_id",
                table: "auction_transactions",
                column: "auction_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_transactions_escrow_id",
                table: "auction_transactions",
                column: "escrow_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_transactions_ledger_journal_id",
                table: "auction_transactions",
                column: "ledger_journal_id");

            migrationBuilder.CreateIndex(
                name: "ix_auction_transactions_transaction_status",
                table: "auction_transactions",
                column: "transaction_status");

            migrationBuilder.CreateIndex(
                name: "ix_auction_transactions_wallet_id",
                table: "auction_transactions",
                column: "wallet_id");

            migrationBuilder.CreateIndex(
                name: "ix_auctions_assigned_proof_reviewer_id",
                table: "auctions",
                column: "assigned_proof_reviewer_id");

            migrationBuilder.CreateIndex(
                name: "ix_auctions_auction_code",
                table: "auctions",
                column: "auction_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_auctions_auction_status",
                table: "auctions",
                column: "auction_status");

            migrationBuilder.CreateIndex(
                name: "ix_auctions_author_id",
                table: "auctions",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "ix_auctions_end_at",
                table: "auctions",
                column: "end_at");

            migrationBuilder.CreateIndex(
                name: "ix_auctions_sim_number_id",
                table: "auctions",
                column: "sim_number_id");

            migrationBuilder.CreateIndex(
                name: "ix_auctions_start_at",
                table: "auctions",
                column: "start_at");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_actor_id",
                table: "audit_logs",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_created_date",
                table: "audit_logs",
                column: "created_date");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_entity_name_entity_id",
                table: "audit_logs",
                columns: new[] { "entity_name", "entity_id" });

            migrationBuilder.CreateIndex(
                name: "ix_bids_auction_id",
                table: "bids",
                column: "auction_id");

            migrationBuilder.CreateIndex(
                name: "ix_bids_auction_id_bid_amount",
                table: "bids",
                columns: new[] { "auction_id", "bid_amount" });

            migrationBuilder.CreateIndex(
                name: "ix_bids_participant_id",
                table: "bids",
                column: "participant_id");

            migrationBuilder.CreateIndex(
                name: "ix_bids_placed_at",
                table: "bids",
                column: "placed_at");

            migrationBuilder.CreateIndex(
                name: "ix_bids_status",
                table: "bids",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversation_assigned_staff_id",
                table: "chat_conversation",
                column: "assigned_staff_id");

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversation_initiator_user_id_last_message_at",
                table: "chat_conversation",
                columns: new[] { "initiator_user_id", "last_message_at" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversation_participant_user_id_last_message_at",
                table: "chat_conversation",
                columns: new[] { "participant_user_id", "last_message_at" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversation_type_initiator_user_id_participant_user_id",
                table: "chat_conversation",
                columns: new[] { "type", "initiator_user_id", "participant_user_id" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_conversation_type_support_status_assigned_staff_id_las",
                table: "chat_conversation",
                columns: new[] { "type", "support_status", "assigned_staff_id", "last_message_at" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_message_conversation_id_created_date",
                table: "chat_message",
                columns: new[] { "conversation_id", "created_date" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_message_conversation_id_is_read_sender_id",
                table: "chat_message",
                columns: new[] { "conversation_id", "is_read", "sender_id" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_message_sender_id",
                table: "chat_message",
                column: "sender_id");

            migrationBuilder.CreateIndex(
                name: "ix_digital_signatures_transfer_contract_id_signature_role",
                table: "digital_signatures",
                columns: new[] { "transfer_contract_id", "signature_role" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_digital_signatures_user_id",
                table: "digital_signatures",
                column: "user_id");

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

            migrationBuilder.CreateIndex(
                name: "ix_dispute_outbox_messages_processed_at_utc_manual_recovery_re",
                table: "dispute_outbox_messages",
                columns: new[] { "processed_at_utc", "manual_recovery_required", "available_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_outbox_messages_ticket_id",
                table: "dispute_outbox_messages",
                column: "ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_proofs_dispute_ticket_id",
                table: "dispute_proofs",
                column: "dispute_ticket_id");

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
                name: "ix_dispute_tickets_complainant_id",
                table: "dispute_tickets",
                column: "complainant_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_complainant_id_create_request_id",
                table: "dispute_tickets",
                columns: new[] { "complainant_id", "create_request_id" },
                unique: true,
                filter: "create_request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_resolved_by_admin_id",
                table: "dispute_tickets",
                column: "resolved_by_admin_id");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_status",
                table: "dispute_tickets",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_status_assigned_to_user_id_review_due_at",
                table: "dispute_tickets",
                columns: new[] { "status", "assigned_to_user_id", "review_due_at" });

            migrationBuilder.CreateIndex(
                name: "ix_dispute_tickets_status_is_priority_created_date_id",
                table: "dispute_tickets",
                columns: new[] { "status", "is_priority", "created_date", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_document_chunks_document_id",
                table: "document_chunks",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "ix_documents_document_name",
                table: "documents",
                column: "document_name");

            migrationBuilder.CreateIndex(
                name: "ix_documents_document_type",
                table: "documents",
                column: "document_type");

            migrationBuilder.CreateIndex(
                name: "ix_documents_status",
                table: "documents",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_escrows_auction_deposit_id",
                table: "escrows",
                column: "auction_deposit_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_escrows_escrow_status",
                table: "escrows",
                column: "escrow_status");

            migrationBuilder.CreateIndex(
                name: "ix_escrows_trade_transaction_id",
                table: "escrows",
                column: "trade_transaction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_format_rhythms_format_rhythm_name",
                table: "format_rhythms",
                column: "format_rhythm_name");

            migrationBuilder.CreateIndex(
                name: "ix_fraud_assessments_assessment_status",
                table: "fraud_assessments",
                column: "assessment_status");

            migrationBuilder.CreateIndex(
                name: "ix_fraud_assessments_participant_id",
                table: "fraud_assessments",
                column: "participant_id");

            migrationBuilder.CreateIndex(
                name: "ix_fraud_assessments_risk_level",
                table: "fraud_assessments",
                column: "risk_level");

            migrationBuilder.CreateIndex(
                name: "ix_identity_verifications_user_profile_id",
                table: "identity_verifications",
                column: "user_profile_id");

            migrationBuilder.CreateIndex(
                name: "ix_identity_verifications_verification_status",
                table: "identity_verifications",
                column: "verification_status");

            migrationBuilder.CreateIndex(
                name: "ix_identity_verifications_verified_by_user_id",
                table: "identity_verifications",
                column: "verified_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_account_type",
                table: "ledger_entries",
                column: "account_type");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_created_at",
                table: "ledger_entries",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_entry_hash",
                table: "ledger_entries",
                column: "entry_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_journal_id",
                table: "ledger_entries",
                column: "journal_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_sequence_number",
                table: "ledger_entries",
                column: "sequence_number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_wallet_id",
                table: "ledger_entries",
                column: "wallet_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_journals_idempotency_key",
                table: "ledger_journals",
                column: "idempotency_key");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_journals_journal_code",
                table: "ledger_journals",
                column: "journal_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ledger_journals_posted_at",
                table: "ledger_journals",
                column: "posted_at");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_journals_transaction_type",
                table: "ledger_journals",
                column: "transaction_type");

            migrationBuilder.CreateIndex(
                name: "ix_notifications_is_read",
                table: "notifications",
                column: "is_read");

            migrationBuilder.CreateIndex(
                name: "ix_notifications_notification_type",
                table: "notifications",
                column: "notification_type");

            migrationBuilder.CreateIndex(
                name: "ix_notifications_reference_type_reference_id",
                table: "notifications",
                columns: new[] { "reference_type", "reference_id" });

            migrationBuilder.CreateIndex(
                name: "ix_notifications_user_account_id",
                table: "notifications",
                column: "user_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_notifications_user_id",
                table: "notifications",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_payment_intents_idempotency_key",
                table: "payment_intents",
                column: "idempotency_key");

            migrationBuilder.CreateIndex(
                name: "ix_payment_intents_intent_code",
                table: "payment_intents",
                column: "intent_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_payment_intents_status",
                table: "payment_intents",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_payment_intents_user_id",
                table: "payment_intents",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_payment_intents_wallet_id",
                table: "payment_intents",
                column: "wallet_id");

            migrationBuilder.CreateIndex(
                name: "ix_phone_prefixes_prefix_value",
                table: "phone_prefixes",
                column: "prefix_value",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_phone_prefixes_sim_carrier_id",
                table: "phone_prefixes",
                column: "sim_carrier_id");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_token",
                table: "refresh_tokens",
                column: "token",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_user_account_id",
                table: "refresh_tokens",
                column: "user_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_user_revoked_expires",
                table: "refresh_tokens",
                columns: new[] { "user_account_id", "is_revoked", "expires_at" });

            migrationBuilder.CreateIndex(
                name: "RoleNameIndex",
                table: "role",
                column: "normalized_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_role_claim_role_id",
                table: "role_claim",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_carriers_carrier_code",
                table: "sim_carriers",
                column: "carrier_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sim_categories_category_code",
                table: "sim_categories",
                column: "category_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sim_category_mappings_sim_category_id",
                table: "sim_category_mappings",
                column: "sim_category_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_category_mappings_sim_number_id_sim_category_id",
                table: "sim_category_mappings",
                columns: new[] { "sim_number_id", "sim_category_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sim_numbers_format_rhythm_id",
                table: "sim_numbers",
                column: "format_rhythm_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_numbers_phone_number",
                table: "sim_numbers",
                column: "phone_number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sim_numbers_phone_prefix_id",
                table: "sim_numbers",
                column: "phone_prefix_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_numbers_sim_status",
                table: "sim_numbers",
                column: "sim_status");

            migrationBuilder.CreateIndex(
                name: "ix_sim_ownerships_ownership_status",
                table: "sim_ownerships",
                column: "ownership_status");

            migrationBuilder.CreateIndex(
                name: "ix_sim_ownerships_sim_number_id",
                table: "sim_ownerships",
                column: "sim_number_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_ownerships_user_account_id",
                table: "sim_ownerships",
                column: "user_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_transfers_sim_transfer_status",
                table: "sim_transfers",
                column: "sim_transfer_status");

            migrationBuilder.CreateIndex(
                name: "ix_sim_transfers_trade_transaction_id",
                table: "sim_transfers",
                column: "trade_transaction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sim_valuations_sim_number_id",
                table: "sim_valuations",
                column: "sim_number_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_valuations_user_account_id",
                table: "sim_valuations",
                column: "user_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_sim_verifications_sim_ownership_id",
                table: "sim_verifications",
                column: "sim_ownership_id");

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

            migrationBuilder.CreateIndex(
                name: "ix_trade_transactions_auction_id",
                table: "trade_transactions",
                column: "auction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_trade_transactions_buyer_id",
                table: "trade_transactions",
                column: "buyer_id");

            migrationBuilder.CreateIndex(
                name: "ix_trade_transactions_seller_id",
                table: "trade_transactions",
                column: "seller_id");

            migrationBuilder.CreateIndex(
                name: "ix_trade_transactions_sim_number_id",
                table: "trade_transactions",
                column: "sim_number_id");

            migrationBuilder.CreateIndex(
                name: "ix_trade_transactions_trade_transaction_code",
                table: "trade_transactions",
                column: "trade_transaction_code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_trade_transactions_trade_transaction_status",
                table: "trade_transactions",
                column: "trade_transaction_status");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_contracts_contract_status",
                table: "transfer_contracts",
                column: "contract_status");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_contracts_trade_transaction_id",
                table: "transfer_contracts",
                column: "trade_transaction_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proof_images_transfer_proof_id",
                table: "transfer_proof_images",
                column: "transfer_proof_id");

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

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_assigned_to_user_id",
                table: "transfer_proofs",
                column: "assigned_to_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_auction_id",
                table: "transfer_proofs",
                column: "auction_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_auction_id_idempotency_key",
                table: "transfer_proofs",
                columns: new[] { "auction_id", "idempotency_key" },
                unique: true,
                filter: "idempotency_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_auction_id_proof_type",
                table: "transfer_proofs",
                columns: new[] { "auction_id", "proof_type" },
                unique: true,
                filter: "proof_status = 'PENDING'");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_auction_id_proof_type_proof_status",
                table: "transfer_proofs",
                columns: new[] { "auction_id", "proof_type", "proof_status" });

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
                name: "ix_transfer_proofs_sim_transfer_id",
                table: "transfer_proofs",
                column: "sim_transfer_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_submitted_by_user_id",
                table: "transfer_proofs",
                column: "submitted_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_transfer_proofs_verified_by_admin_id",
                table: "transfer_proofs",
                column: "verified_by_admin_id");

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                table: "user_account",
                column: "normalized_email");

            migrationBuilder.CreateIndex(
                name: "UserNameIndex",
                table: "user_account",
                column: "normalized_user_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_claim_user_id",
                table: "user_claim",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_login_user_id",
                table: "user_login",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_profiles_identity_number",
                table: "user_profiles",
                column: "identity_number",
                unique: true,
                filter: "identity_number IS NOT NULL AND identity_number <> ''");

            migrationBuilder.CreateIndex(
                name: "ix_user_profiles_phone_number",
                table: "user_profiles",
                column: "phone_number",
                unique: true,
                filter: "phone_number IS NOT NULL AND phone_number <> ''");

            migrationBuilder.CreateIndex(
                name: "ix_user_profiles_user_account_id",
                table: "user_profiles",
                column: "user_account_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_role_role_id",
                table: "user_role",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_security_profiles_user_account_id",
                table: "user_security_profiles",
                column: "user_account_id",
                unique: true,
                filter: "is_active = true AND user_security_profile_status = 'ACTIVE'");

            migrationBuilder.CreateIndex(
                name: "ix_user_security_profiles_user_account_id_user_security_profil",
                table: "user_security_profiles",
                columns: new[] { "user_account_id", "user_security_profile_status" });

            migrationBuilder.CreateIndex(
                name: "ix_wallet_transactions_transaction_code",
                table: "wallet_transactions",
                column: "transaction_code");

            migrationBuilder.CreateIndex(
                name: "ix_wallet_transactions_transaction_status",
                table: "wallet_transactions",
                column: "transaction_status");

            migrationBuilder.CreateIndex(
                name: "ix_wallet_transactions_wallet_id",
                table: "wallet_transactions",
                column: "wallet_id");

            migrationBuilder.CreateIndex(
                name: "ix_wallet_transactions_wallet_transaction_type",
                table: "wallet_transactions",
                column: "wallet_transaction_type");

            migrationBuilder.CreateIndex(
                name: "ix_wallets_user_account_id",
                table: "wallets",
                column: "user_account_id",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_auction_deposits_auction_transactions_auction_transaction_id",
                table: "auction_deposits",
                column: "auction_transaction_id",
                principalTable: "auction_transactions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_auction_participants_user_account_user_account_id",
                table: "auction_participants");

            migrationBuilder.DropForeignKey(
                name: "fk_auctions_user_account_assigned_proof_reviewer_id",
                table: "auctions");

            migrationBuilder.DropForeignKey(
                name: "fk_auctions_user_account_author_id",
                table: "auctions");

            migrationBuilder.DropForeignKey(
                name: "fk_trade_transactions_user_account_buyer_id",
                table: "trade_transactions");

            migrationBuilder.DropForeignKey(
                name: "fk_trade_transactions_user_account_seller_id",
                table: "trade_transactions");

            migrationBuilder.DropForeignKey(
                name: "fk_wallets_user_account_user_account_id",
                table: "wallets");

            migrationBuilder.DropForeignKey(
                name: "fk_auction_participants_auctions_auction_id",
                table: "auction_participants");

            migrationBuilder.DropForeignKey(
                name: "fk_auction_transactions_auctions_auction_id",
                table: "auction_transactions");

            migrationBuilder.DropForeignKey(
                name: "fk_trade_transactions_auctions_auction_id",
                table: "trade_transactions");

            migrationBuilder.DropForeignKey(
                name: "fk_phone_prefixes_sim_carriers_sim_carrier_id",
                table: "phone_prefixes");

            migrationBuilder.DropForeignKey(
                name: "fk_auction_deposits_auction_participants_participant_id",
                table: "auction_deposits");

            migrationBuilder.DropForeignKey(
                name: "fk_auction_deposits_auction_transactions_auction_transaction_id",
                table: "auction_deposits");

            migrationBuilder.DropTable(
                name: "ai_consultation_messages");

            migrationBuilder.DropTable(
                name: "ai_evaluation_results");

            migrationBuilder.DropTable(
                name: "auction_alert_deliveries");

            migrationBuilder.DropTable(
                name: "auction_alert_events");

            migrationBuilder.DropTable(
                name: "auction_alert_preferences");

            migrationBuilder.DropTable(
                name: "auction_results");

            migrationBuilder.DropTable(
                name: "auction_rules");

            migrationBuilder.DropTable(
                name: "audit_logs");

            migrationBuilder.DropTable(
                name: "bids");

            migrationBuilder.DropTable(
                name: "chat_message");

            migrationBuilder.DropTable(
                name: "digital_signatures");

            migrationBuilder.DropTable(
                name: "dispute_assets");

            migrationBuilder.DropTable(
                name: "dispute_events");

            migrationBuilder.DropTable(
                name: "dispute_financial_settlements");

            migrationBuilder.DropTable(
                name: "dispute_outbox_messages");

            migrationBuilder.DropTable(
                name: "dispute_proofs");

            migrationBuilder.DropTable(
                name: "document_chunks");

            migrationBuilder.DropTable(
                name: "fraud_assessments");

            migrationBuilder.DropTable(
                name: "identity_verifications");

            migrationBuilder.DropTable(
                name: "ledger_entries");

            migrationBuilder.DropTable(
                name: "payment_intents");

            migrationBuilder.DropTable(
                name: "refresh_tokens");

            migrationBuilder.DropTable(
                name: "role_claim");

            migrationBuilder.DropTable(
                name: "sim_category_mappings");

            migrationBuilder.DropTable(
                name: "sim_valuations");

            migrationBuilder.DropTable(
                name: "sim_verifications");

            migrationBuilder.DropTable(
                name: "trade_dispute_holds");

            migrationBuilder.DropTable(
                name: "transfer_proof_images");

            migrationBuilder.DropTable(
                name: "transfer_proof_outbox_messages");

            migrationBuilder.DropTable(
                name: "transfer_proof_review_events");

            migrationBuilder.DropTable(
                name: "user_claim");

            migrationBuilder.DropTable(
                name: "user_login");

            migrationBuilder.DropTable(
                name: "user_role");

            migrationBuilder.DropTable(
                name: "user_security_profiles");

            migrationBuilder.DropTable(
                name: "user_token");

            migrationBuilder.DropTable(
                name: "wallet_transactions");

            migrationBuilder.DropTable(
                name: "ai_consultation_sessions");

            migrationBuilder.DropTable(
                name: "ai_telemetry_logs");

            migrationBuilder.DropTable(
                name: "notifications");

            migrationBuilder.DropTable(
                name: "chat_conversation");

            migrationBuilder.DropTable(
                name: "transfer_contracts");

            migrationBuilder.DropTable(
                name: "documents");

            migrationBuilder.DropTable(
                name: "user_profiles");

            migrationBuilder.DropTable(
                name: "sim_categories");

            migrationBuilder.DropTable(
                name: "sim_ownerships");

            migrationBuilder.DropTable(
                name: "dispute_tickets");

            migrationBuilder.DropTable(
                name: "transfer_proofs");

            migrationBuilder.DropTable(
                name: "role");

            migrationBuilder.DropTable(
                name: "sim_transfers");

            migrationBuilder.DropTable(
                name: "user_account");

            migrationBuilder.DropTable(
                name: "auctions");

            migrationBuilder.DropTable(
                name: "sim_carriers");

            migrationBuilder.DropTable(
                name: "auction_participants");

            migrationBuilder.DropTable(
                name: "auction_transactions");

            migrationBuilder.DropTable(
                name: "escrows");

            migrationBuilder.DropTable(
                name: "ledger_journals");

            migrationBuilder.DropTable(
                name: "wallets");

            migrationBuilder.DropTable(
                name: "auction_deposits");

            migrationBuilder.DropTable(
                name: "trade_transactions");

            migrationBuilder.DropTable(
                name: "sim_numbers");

            migrationBuilder.DropTable(
                name: "format_rhythms");

            migrationBuilder.DropTable(
                name: "phone_prefixes");
        }
    }
}
