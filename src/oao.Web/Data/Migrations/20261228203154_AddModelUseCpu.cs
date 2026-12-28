using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace oao.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddModelUseCpu : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "UseCpu",
                table: "ModelProfiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UseCpu",
                table: "ModelProfiles");
        }
    }
}
