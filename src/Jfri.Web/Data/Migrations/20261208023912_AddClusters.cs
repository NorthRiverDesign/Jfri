using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jfri.Web.Data.Migrations
{
	/// <inheritdoc />
	public partial class AddClusters : Migration
	{
		/// <inheritdoc />
		protected override void Up(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.AddColumn<string>(
				name: "EncryptedClusterToken",
				table: "Servers",
				type: "TEXT",
				nullable: true);

			migrationBuilder.AddColumn<string>(
				name: "LoadBalancerId",
				table: "Servers",
				type: "TEXT",
				nullable: true);

			migrationBuilder.AddColumn<string>(
				name: "LoadBalancerIp",
				table: "Servers",
				type: "TEXT",
				nullable: true);

			migrationBuilder.AddColumn<int>(
				name: "Nodes",
				table: "Servers",
				type: "INTEGER",
				nullable: false,
				defaultValue: 0);

			migrationBuilder.AddColumn<int>(
				name: "PrimaryServerId",
				table: "Servers",
				type: "INTEGER",
				nullable: true);
		}

		/// <inheritdoc />
		protected override void Down(MigrationBuilder migrationBuilder)
		{
			migrationBuilder.DropColumn(
				name: "EncryptedClusterToken",
				table: "Servers");

			migrationBuilder.DropColumn(
				name: "LoadBalancerId",
				table: "Servers");

			migrationBuilder.DropColumn(
				name: "LoadBalancerIp",
				table: "Servers");

			migrationBuilder.DropColumn(
				name: "Nodes",
				table: "Servers");

			migrationBuilder.DropColumn(
				name: "PrimaryServerId",
				table: "Servers");
		}
	}
}
