using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Data;

public class AppDbContext : IdentityDbContext<ApplicationUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<Photo> Photos => Set<Photo>();

    public DbSet<Hashtag> Hashtags => Set<Hashtag>();

    public DbSet<PhotoHashtag> PhotoHashtags => Set<PhotoHashtag>();

    public DbSet<UploadHistory> UploadHistories => Set<UploadHistory>();

    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Existing users get FREE when the column is added.
        builder.Entity<ApplicationUser>()
            .Property(user => user.CurrentPackage)
            .HasDefaultValue("FREE");

        // Deleting a user keeps their photos, but without an owner.
        builder.Entity<Photo>()
            .HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(photo => photo.OwnerId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<Hashtag>()
            .HasIndex(hashtag => hashtag.Name)
            .IsUnique();

        builder.Entity<PhotoHashtag>()
            .HasKey(link => new { link.PhotoId, link.HashtagId });

        builder.Entity<PhotoHashtag>()
            .HasOne<Photo>()
            .WithMany()
            .HasForeignKey(link => link.PhotoId);

        builder.Entity<PhotoHashtag>()
            .HasOne<Hashtag>()
            .WithMany()
            .HasForeignKey(link => link.HashtagId);

        // Upload history belongs to a user. PhotoId has no foreign key on purpose,
        // because the history must stay when the photo is deleted.
        builder.Entity<UploadHistory>()
            .HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(history => history.UserId);

        // Daily usage is counted with: WHERE UserId = ... AND UploadedAtUtc >= today.
        builder.Entity<UploadHistory>()
            .HasIndex(history => new { history.UserId, history.UploadedAtUtc });

        // Each photo is counted once. This also stops the migration backfill from adding a photo twice.
        builder.Entity<UploadHistory>()
            .HasIndex(history => history.PhotoId)
            .IsUnique();

        // The activity log has no foreign keys, so deleting a user or a photo never deletes its history.
        builder.Entity<ActivityLog>(entity =>
        {
            entity.Property(activity => activity.UserId).HasMaxLength(450);
            entity.Property(activity => activity.ActorRole).HasMaxLength(16);
            entity.Property(activity => activity.Action).HasMaxLength(64);
            entity.Property(activity => activity.TargetType).HasMaxLength(32);
            entity.Property(activity => activity.TargetId).HasMaxLength(450);
            entity.Property(activity => activity.Details).HasMaxLength(ActivityEvent.MaxDetailsLength);

            // The admin list is sorted by time and filtered by user or action.
            entity.HasIndex(activity => activity.TimestampUtc);
            entity.HasIndex(activity => new { activity.UserId, activity.TimestampUtc });
            entity.HasIndex(activity => new { activity.Action, activity.TimestampUtc });
        });
    }
}
