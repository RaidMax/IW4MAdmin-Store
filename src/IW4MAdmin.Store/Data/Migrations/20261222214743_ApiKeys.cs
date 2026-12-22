using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IW4MAdmin.Store.Data.Migrations
{
    /// <inheritdoc />
    public partial class ApiKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ApiKeyCreatedAt",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ApiKeyExpiresAt",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApiKeyHash",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApiKeyHint",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ApiKeyLastUsedAt",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsApiBlocked",
                table: "Accounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_ApiKeyHash",
                table: "Accounts",
                column: "ApiKeyHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Accounts_ApiKeyHash",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "ApiKeyCreatedAt",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "ApiKeyExpiresAt",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "ApiKeyHash",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "ApiKeyHint",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "ApiKeyLastUsedAt",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "IsApiBlocked",
                table: "Accounts");
        }
    }
}
