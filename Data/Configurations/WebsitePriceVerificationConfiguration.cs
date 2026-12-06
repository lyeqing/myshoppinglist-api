using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using myshoppinglist_api.Models;

namespace myshoppinglist_api.Data.Configurations;

public sealed class WebsitePriceVerificationConfiguration : IEntityTypeConfiguration<WebsitePriceVerification>
{
    public void Configure(EntityTypeBuilder<WebsitePriceVerification> b)
    {
        b.HasKey(x => x.Id);
        b.HasIndex(x => new { x.UserAccountId, x.RequestId }).IsUnique();
        b.HasIndex(x => new { x.UserAccountId, x.CandidateId, x.CreatedAt });
        b.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserAccountId).OnDelete(DeleteBehavior.Restrict);
        // Target IDs are historical receipts. Deleting a list must not delete evidence.
        b.HasOne<ShopProduct>().WithMany().HasForeignKey(x => x.MappingId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ContributionObservation>().WithMany().HasForeignKey(x => x.ContributionObservationId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.InputHash).HasMaxLength(64);
        b.Property(x => x.ResponseHash).HasMaxLength(64);
        b.Property(x => x.Url).HasMaxLength(2048);
        b.Property(x => x.Retailer).HasMaxLength(20);
        b.Property(x => x.Status).HasMaxLength(40);
        b.Property(x => x.PolicyVersion).HasMaxLength(40);
        b.Property(x => x.EvidenceJson).HasMaxLength(12000);
        b.Property(x => x.ResultJson).HasMaxLength(12000);
    }
}
