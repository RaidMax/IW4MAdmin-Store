using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IW4MAdmin.Store.Data.Migrations
{
    /// <inheritdoc />
    public partial class PluginTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Tags",
                table: "Plugins",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Tags",
                table: "Plugins");
        }
    }
}
