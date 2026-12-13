using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace myshoppinglist_api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddShoppingListGroupChoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsGroupChoice",
                table: "ShoppingListProducts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "ResearchGroupId",
                table: "ShoppingListProducts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShoppingListProducts_ResearchGroupId",
                table: "ShoppingListProducts",
                column: "ResearchGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_ShoppingListProducts_ShoppingListId_ResearchGroupId",
                table: "ShoppingListProducts",
                columns: new[] { "ShoppingListId", "ResearchGroupId" },
                unique: true,
                filter: "\"IsGroupChoice\" AND \"ResearchGroupId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ShoppingListProducts_GroupChoice",
                table: "ShoppingListProducts",
                sql: "NOT \"IsGroupChoice\" OR (\"ResearchGroupId\" IS NOT NULL AND \"PreferredShopId\" IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_ShoppingListProducts_ResearchJobs_ResearchGroupId",
                table: "ShoppingListProducts",
                column: "ResearchGroupId",
                principalTable: "ResearchJobs",
                principalColumn: "Id");
            migrationBuilder.Sql("""
                ALTER TABLE "ShoppingListProducts" ALTER CONSTRAINT "FK_ShoppingListProducts_ResearchJobs_ResearchGroupId" DEFERRABLE INITIALLY DEFERRED;
                WITH ranked AS (
                    SELECT i."Id", c."ResearchJobId", row_number() OVER (PARTITION BY i."Id" ORDER BY j."CreatedAt" DESC, c."Id" DESC) AS rank
                    FROM "ShoppingListProducts" i JOIN "ShoppingLists" l ON l."Id"=i."ShoppingListId"
                    JOIN "Products" p ON p."Id"=i."ProductId" AND p."UserAccountId"=l."UserAccountId"
                    JOIN "ResearchCandidates" c ON c."SelectedProductId"=p."Id" AND c."UserAccountId"=l."UserAccountId" AND c."Validation"='AcceptedUnverified'
                    JOIN "ResearchJobs" j ON j."Id"=c."ResearchJobId" AND j."UserAccountId"=l."UserAccountId"
                    WHERE EXISTS (SELECT 1 FROM "ShopProducts" m JOIN "Shops" s ON s."Id"=m."ShopId"
                        WHERE m."ProductId"=p."Id" AND m."UserAccountId"=l."UserAccountId" AND m."IsActive" AND s."IsActive"
                        AND m."ProductUrl"=c."ReportJson"::jsonb->>'url' AND s."Code"=c."ReportJson"::jsonb->>'retailer')
                ) UPDATE "ShoppingListProducts" i SET "ResearchGroupId"=r."ResearchJobId" FROM ranked r WHERE i."Id"=r."Id" AND r.rank=1;
                WITH single_store AS (
                    SELECT i."Id", min(m."ShopId") AS shop FROM "ShoppingListProducts" i
                    JOIN "ResearchCandidates" c ON c."ResearchJobId"=i."ResearchGroupId" AND c."SelectedProductId"=i."ProductId" AND c."Validation"='AcceptedUnverified'
                    JOIN "ShopProducts" m ON m."ProductId"=i."ProductId" AND m."UserAccountId"=c."UserAccountId" AND m."IsActive" AND m."ProductUrl"=(c."ReportJson"::jsonb->>'url')
                    JOIN "Shops" s ON s."Id"=m."ShopId" AND s."IsActive" AND s."Code"=(c."ReportJson"::jsonb->>'retailer')
                    WHERE NOT EXISTS (SELECT 1 FROM "ShoppingListProducts" other WHERE other."ShoppingListId"=i."ShoppingListId"
                        AND other."ResearchGroupId"=i."ResearchGroupId" AND other."Id"<>i."Id")
                    GROUP BY i."Id" HAVING count(DISTINCT m."ShopId")=1
                ) UPDATE "ShoppingListProducts" i SET "IsGroupChoice"=true, "PreferredShopId"=s.shop FROM single_store s
                    WHERE i."Id"=s."Id" AND (i."PreferredShopId" IS NULL OR i."PreferredShopId"=s.shop);
                CREATE FUNCTION shopping_group_owner_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP='UPDATE' AND OLD."ResearchGroupId" IS NOT NULL AND NEW."ResearchGroupId" IS DISTINCT FROM OLD."ResearchGroupId" THEN
                        RAISE EXCEPTION 'Shopping research group membership is immutable';
                    END IF;
                    IF NEW."ResearchGroupId" IS NOT NULL AND NOT EXISTS (
                        SELECT 1 FROM "ShoppingLists" l JOIN "ResearchJobs" j ON j."UserAccountId"=l."UserAccountId"
                        JOIN "Products" p ON p."UserAccountId"=l."UserAccountId" AND p."Id"=NEW."ProductId"
                        JOIN "ResearchCandidates" c ON c."ResearchJobId"=j."Id" AND c."UserAccountId"=l."UserAccountId"
                            AND c."SelectedProductId"=p."Id" AND c."Validation"='AcceptedUnverified'
                        WHERE l."Id"=NEW."ShoppingListId" AND j."Id"=NEW."ResearchGroupId") THEN
                        RAISE EXCEPTION 'Shopping research group ownership conflict';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER shopping_group_owner_guard BEFORE INSERT OR UPDATE OF "ResearchGroupId", "ProductId", "ShoppingListId"
                    ON "ShoppingListProducts" FOR EACH ROW EXECUTE FUNCTION shopping_group_owner_guard();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN IF EXISTS (SELECT 1 FROM "ShoppingListProducts" WHERE "ResearchGroupId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Shopping group choices exist; preserve them and roll forward instead.'; END IF; END $$;
                DROP TRIGGER shopping_group_owner_guard ON "ShoppingListProducts";
                DROP FUNCTION shopping_group_owner_guard();
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_ShoppingListProducts_ResearchJobs_ResearchGroupId",
                table: "ShoppingListProducts");

            migrationBuilder.DropIndex(
                name: "IX_ShoppingListProducts_ResearchGroupId",
                table: "ShoppingListProducts");

            migrationBuilder.DropIndex(
                name: "IX_ShoppingListProducts_ShoppingListId_ResearchGroupId",
                table: "ShoppingListProducts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ShoppingListProducts_GroupChoice",
                table: "ShoppingListProducts");

            migrationBuilder.DropColumn(
                name: "IsGroupChoice",
                table: "ShoppingListProducts");

            migrationBuilder.DropColumn(
                name: "ResearchGroupId",
                table: "ShoppingListProducts");
        }
    }
}
