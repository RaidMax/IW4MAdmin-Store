using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IW4MAdmin.Store.Data.Migrations
{
    /// <inheritdoc />
    public partial class PaidPlugins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Billing",
                table: "Plugins",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "Plugins",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PriceAmount",
                table: "Plugins",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CanSell",
                table: "Accounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "StripeAccountId",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripePortalId",
                table: "Accounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Licenses",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PluginId = table.Column<int>(type: "INTEGER", nullable: false),
                    AccountId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    State = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StripeAccountId = table.Column<string>(type: "TEXT", nullable: true),
                    CheckoutSessionId = table.Column<string>(type: "TEXT", nullable: true),
                    PaymentIntentId = table.Column<string>(type: "TEXT", nullable: true),
                    StripeSubscriptionId = table.Column<string>(type: "TEXT", nullable: true),
                    CustomerId = table.Column<string>(type: "TEXT", nullable: true),
                    PeriodEndsAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IsCancelled = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsPastDue = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsPaused = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Licenses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Licenses_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Licenses_Plugins_PluginId",
                        column: x => x.PluginId,
                        principalTable: "Plugins",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_StripeAccountId",
                table: "Accounts",
                column: "StripeAccountId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Licenses_AccountId",
                table: "Licenses",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Licenses_CheckoutSessionId",
                table: "Licenses",
                column: "CheckoutSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Licenses_PaymentIntentId",
                table: "Licenses",
                column: "PaymentIntentId");

            migrationBuilder.CreateIndex(
                name: "IX_Licenses_PluginId_AccountId",
                table: "Licenses",
                columns: new[] { "PluginId", "AccountId" });

            migrationBuilder.CreateIndex(
                name: "IX_Licenses_StripeSubscriptionId",
                table: "Licenses",
                column: "StripeSubscriptionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Licenses");

            migrationBuilder.DropIndex(
                name: "IX_Accounts_StripeAccountId",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "Billing",
                table: "Plugins");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "Plugins");

            migrationBuilder.DropColumn(
                name: "PriceAmount",
                table: "Plugins");

            migrationBuilder.DropColumn(
                name: "CanSell",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "StripeAccountId",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "StripePortalId",
                table: "Accounts");
        }
    }
}
