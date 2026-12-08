using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jfri.Web.Data.Migrations
{
	/// <inheritdoc />
	public partial class AddServerProviderBackups : Migration
	{
		/// <inheritdoc />
		protected override void Up(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.AddColumn<bool>(
				name: "ProviderBackups",
				table: "Servers",
				type: "INTEGER",
				nullable: true);
		}

		/// <inheritdoc />
		protected override void Down(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.DropColumn(
				name: "ProviderBackups",
				table: "Servers");
		}
	}
}
