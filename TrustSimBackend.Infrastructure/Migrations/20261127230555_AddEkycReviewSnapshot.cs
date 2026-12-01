using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TrustSimBackend.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddEkycReviewSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "kyc_version",
                table: "user_profiles",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTime>(
                name: "review_expires_at",
                table: "identity_verifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "review_version",
                table: "identity_verifications",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<string>(
                name: "reviewed_data_json",
                table: "identity_verifications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "user_confirmed_at",
                table: "identity_verifications",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "kyc_version",
                table: "user_profiles");

            migrationBuilder.DropColumn(
                name: "review_expires_at",
                table: "identity_verifications");

            migrationBuilder.DropColumn(
                name: "review_version",
                table: "identity_verifications");

            migrationBuilder.DropColumn(
                name: "reviewed_data_json",
                table: "identity_verifications");

            migrationBuilder.DropColumn(
                name: "user_confirmed_at",
                table: "identity_verifications");
        }
    }
}
