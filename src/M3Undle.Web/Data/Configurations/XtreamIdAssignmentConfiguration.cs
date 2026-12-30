using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace M3Undle.Web.Data.Configurations;

public sealed class XtreamIdAssignmentConfiguration : IEntityTypeConfiguration<XtreamIdAssignment>
{
    public void Configure(EntityTypeBuilder<XtreamIdAssignment> builder)
    {
        builder.ToTable("xtream_id_assignments");

        builder.HasKey(x => new { x.ProfileId, x.Kind, x.NumericId });
        builder.Property(x => x.ProfileId).HasColumnName("profile_id");
        builder.Property(x => x.Kind).HasColumnName("kind");
        builder.Property(x => x.NumericId).HasColumnName("numeric_id").ValueGeneratedNever();
        builder.Property(x => x.Identity).HasColumnName("identity").IsRequired();

        builder.HasOne(x => x.Profile)
            .WithMany()
            .HasForeignKey(x => x.ProfileId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
