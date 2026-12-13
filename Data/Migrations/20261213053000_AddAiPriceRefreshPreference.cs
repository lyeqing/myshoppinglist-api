using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace myshoppinglist_api.Data.Migrations;

public partial class AddAiPriceRefreshPreference : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<bool>(
        name: "AutoRefreshAiPrices", table: "UserAccounts", type: "boolean", nullable: false, defaultValue: false);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DO $$ BEGIN IF EXISTS (SELECT 1 FROM "UserAccounts" WHERE "AutoRefreshAiPrices") THEN RAISE EXCEPTION 'Disable automatic AI price refresh before rolling back its preference'; END IF; END $$;""");
        migrationBuilder.DropColumn(name: "AutoRefreshAiPrices", table: "UserAccounts");
    }
}
