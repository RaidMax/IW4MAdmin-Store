using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IW4MAdmin.Store.Data.Migrations
{
    /// <inheritdoc />
    public partial class ScriptCapability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "LoadsScripts",
                table: "Instances",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LoadsScripts",
                table: "Instances");
        }
    }
}
