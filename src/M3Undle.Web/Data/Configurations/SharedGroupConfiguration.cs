using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace M3Undle.Web.Data.Configurations;

public sealed class SharedGroupConfiguration : IEntityTypeConfiguration<SharedGroup>
{
    public void Configure(EntityTypeBuilder<SharedGroup> builder)
    {
        builder.ToTable("shared_groups");

        builder.HasKey(x => x.SharedGroupId);
        builder.Property(x => x.SharedGroupId).HasColumnName("shared_group_id");
        builder.Property(x => x.Name).HasColumnName("name").IsRequired().UseCollation("NOCASE");
        builder.Property(x => x.DisplayName).HasColumnName("display_name").IsRequired();
        builder.Property(x => x.ChannelMode).HasColumnName("channel_mode").IsRequired();
        builder.Property(x => x.TrackingPolicy).HasColumnName("tracking_policy").IsRequired();
        builder.Property(x => x.TrackingKeywords).HasColumnName("tracking_keywords");
        builder.Property(x => x.AutoNumStart).HasColumnName("auto_num_start");
        builder.Property(x => x.AutoNumEnd).HasColumnName("auto_num_end");
        builder.Property(x => x.CreatedUtc).HasColumnName("created_utc").IsRequired();
        builder.Property(x => x.UpdatedUtc).HasColumnName("updated_utc").IsRequired();

        builder.HasIndex(x => x.Name).IsUnique().HasDatabaseName("idx_shared_groups_name_unique");
    }
}

public sealed class SharedGroupChannelConfiguration : IEntityTypeConfiguration<SharedGroupChannel>
{
    public void Configure(EntityTypeBuilder<SharedGroupChannel> builder)
    {
        builder.ToTable("shared_group_channels");

        builder.HasKey(x => x.SharedGroupChannelId);
        builder.Property(x => x.SharedGroupChannelId).HasColumnName("shared_group_channel_id");
        builder.Property(x => x.SharedGroupId).HasColumnName("shared_group_id").IsRequired();
        builder.Property(x => x.ProviderChannelId).HasColumnName("provider_channel_id").IsRequired();
        builder.Property(x => x.State).HasColumnName("state").IsRequired();
        builder.Property(x => x.Position).HasColumnName("position");
        builder.Property(x => x.ChannelNumber).HasColumnName("channel_number");
        builder.Property(x => x.DisplayNameOverride).HasColumnName("display_name_override");
        builder.Property(x => x.TvgIdOverride).HasColumnName("tvg_id_override");
        builder.Property(x => x.CreatedUtc).HasColumnName("created_utc").IsRequired();
        builder.Property(x => x.UpdatedUtc).HasColumnName("updated_utc").IsRequired();

        builder.HasIndex(x => new { x.SharedGroupId, x.ProviderChannelId })
            .IsUnique()
            .HasDatabaseName("idx_shared_group_channels_unique");

        builder.HasOne(x => x.SharedGroup)
            .WithMany(x => x.Channels)
            .HasForeignKey(x => x.SharedGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ProviderChannel)
            .WithMany()
            .HasForeignKey(x => x.ProviderChannelId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SharedGroupChannelSourceConfiguration : IEntityTypeConfiguration<SharedGroupChannelSource>
{
    public void Configure(EntityTypeBuilder<SharedGroupChannelSource> builder)
    {
        builder.ToTable("shared_group_channel_sources");

        builder.HasKey(x => new { x.SharedGroupChannelId, x.ProviderChannelId });
        builder.Property(x => x.SharedGroupChannelId).HasColumnName("shared_group_channel_id");
        builder.Property(x => x.ProviderChannelId).HasColumnName("provider_channel_id");
        builder.Property(x => x.Priority).HasColumnName("priority").IsRequired();

        builder.HasOne(x => x.Channel)
            .WithMany(x => x.Sources)
            .HasForeignKey(x => x.SharedGroupChannelId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ProviderChannel)
            .WithMany()
            .HasForeignKey(x => x.ProviderChannelId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SharedGroupProviderLinkConfiguration : IEntityTypeConfiguration<SharedGroupProviderLink>
{
    public void Configure(EntityTypeBuilder<SharedGroupProviderLink> builder)
    {
        builder.ToTable("shared_group_provider_links");

        builder.HasKey(x => new { x.SharedGroupId, x.ProviderGroupId });
        builder.Property(x => x.SharedGroupId).HasColumnName("shared_group_id");
        builder.Property(x => x.ProviderGroupId).HasColumnName("provider_group_id");
        builder.Property(x => x.CreatedUtc).HasColumnName("created_utc").IsRequired();

        builder.HasOne(x => x.SharedGroup)
            .WithMany(x => x.ProviderLinks)
            .HasForeignKey(x => x.SharedGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ProviderGroup)
            .WithMany()
            .HasForeignKey(x => x.ProviderGroupId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ProfileSharedGroupConfiguration : IEntityTypeConfiguration<ProfileSharedGroup>
{
    public void Configure(EntityTypeBuilder<ProfileSharedGroup> builder)
    {
        builder.ToTable("profile_shared_groups");

        builder.HasKey(x => new { x.ProfileId, x.SharedGroupId });
        builder.Property(x => x.ProfileId).HasColumnName("profile_id");
        builder.Property(x => x.SharedGroupId).HasColumnName("shared_group_id");
        builder.Property(x => x.Position).HasColumnName("position").IsRequired();
        builder.Property(x => x.CreatedUtc).HasColumnName("created_utc").IsRequired();

        builder.HasOne(x => x.Profile)
            .WithMany()
            .HasForeignKey(x => x.ProfileId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.SharedGroup)
            .WithMany(x => x.Profiles)
            .HasForeignKey(x => x.SharedGroupId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
