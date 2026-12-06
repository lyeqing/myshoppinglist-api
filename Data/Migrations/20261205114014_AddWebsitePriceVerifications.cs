using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace myshoppinglist_api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWebsitePriceVerifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WebsitePriceVerifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserAccountId = table.Column<long>(type: "bigint", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ListId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExpectedUpdatedDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    Retailer = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    PolicyVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ResponseHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EvidenceJson = table.Column<string>(type: "character varying(12000)", maxLength: 12000, nullable: false),
                    ResultJson = table.Column<string>(type: "character varying(12000)", maxLength: 12000, nullable: false),
                    MappingId = table.Column<long>(type: "bigint", nullable: true),
                    ContributionObservationId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebsitePriceVerifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WebsitePriceVerifications_ContributionObservations_Contribu~",
                        column: x => x.ContributionObservationId,
                        principalTable: "ContributionObservations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WebsitePriceVerifications_ShopProducts_MappingId",
                        column: x => x.MappingId,
                        principalTable: "ShopProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WebsitePriceVerifications_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WebsitePriceVerifications_ContributionObservationId",
                table: "WebsitePriceVerifications",
                column: "ContributionObservationId");

            migrationBuilder.CreateIndex(
                name: "IX_WebsitePriceVerifications_MappingId",
                table: "WebsitePriceVerifications",
                column: "MappingId");

            migrationBuilder.CreateIndex(
                name: "IX_WebsitePriceVerifications_UserAccountId_CandidateId_Created~",
                table: "WebsitePriceVerifications",
                columns: new[] { "UserAccountId", "CandidateId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WebsitePriceVerifications_UserAccountId_RequestId",
                table: "WebsitePriceVerifications",
                columns: new[] { "UserAccountId", "RequestId" },
                unique: true);
            migrationBuilder.Sql("""
                CREATE FUNCTION website_price_receipt_guard() RETURNS trigger LANGUAGE plpgsql AS $body$
                BEGIN
                  IF TG_OP = 'UPDATE' THEN
                    IF OLD."CompletedAt" IS NOT NULL OR
                      (NEW."Id", NEW."UserAccountId", NEW."RequestId", NEW."InputHash", NEW."ListId", NEW."ItemId", NEW."CandidateId", NEW."ExpectedUpdatedDate", NEW."Url", NEW."Retailer", NEW."CreatedAt", NEW."PolicyVersion")
                      IS DISTINCT FROM
                      (OLD."Id", OLD."UserAccountId", OLD."RequestId", OLD."InputHash", OLD."ListId", OLD."ItemId", OLD."CandidateId", OLD."ExpectedUpdatedDate", OLD."Url", OLD."Retailer", OLD."CreatedAt", OLD."PolicyVersion") THEN
                      RAISE EXCEPTION 'Website price receipt evidence is immutable';
                    END IF;
                  END IF;
                  IF NEW."MappingId" IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM "ShopProducts" m JOIN "Products" p ON p."Id" = m."ProductId"
                    WHERE m."Id" = NEW."MappingId" AND m."UserAccountId" = NEW."UserAccountId" AND p."UserAccountId" = NEW."UserAccountId") THEN
                    RAISE EXCEPTION 'Website price mapping must belong to the same account';
                  END IF;
                  IF NEW."ContributionObservationId" IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM "ContributionObservations" o WHERE o."Id" = NEW."ContributionObservationId"
                    AND o."UserAccountId" = NEW."UserAccountId" AND o."Source" = 'WebsitePriceCheck' AND o."Url" = NEW."Url") THEN
                    RAISE EXCEPTION 'Website price provenance must belong to the same account';
                  END IF;
                  RETURN NEW;
                END; $body$;
                CREATE TRIGGER website_price_receipt_guard BEFORE INSERT OR UPDATE ON "WebsitePriceVerifications"
                  FOR EACH ROW EXECUTE FUNCTION website_price_receipt_guard();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                  IF EXISTS (SELECT 1 FROM "WebsitePriceVerifications") THEN
                    RAISE EXCEPTION 'Cannot remove populated website price verification receipts';
                  END IF;
                END $$;
                DROP TRIGGER website_price_receipt_guard ON "WebsitePriceVerifications";
                DROP FUNCTION website_price_receipt_guard();
                """);
            migrationBuilder.DropTable(
                name: "WebsitePriceVerifications");
        }
    }
}
