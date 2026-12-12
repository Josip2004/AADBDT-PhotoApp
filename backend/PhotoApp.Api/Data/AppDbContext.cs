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

        builder.Entity<ApplicationUser>()
            .Property(user => user.CurrentPackage)
            .HasDefaultValue("FREE");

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

        builder.Entity<UploadHistory>()
            .HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(history => history.UserId);

        builder.Entity<UploadHistory>()
            .HasIndex(history => new { history.UserId, history.UploadedAtUtc });

        builder.Entity<UploadHistory>()
            .HasIndex(history => history.PhotoId)
            .IsUnique();

        builder.Entity<ActivityLog>(entity =>
        {
            entity.Property(activity => activity.UserId).HasMaxLength(450);
            entity.Property(activity => activity.ActorRole).HasMaxLength(16);
            entity.Property(activity => activity.Action).HasMaxLength(64);
            entity.Property(activity => activity.TargetType).HasMaxLength(32);
            entity.Property(activity => activity.TargetId).HasMaxLength(450);
            entity.Property(activity => activity.Details).HasMaxLength(ActivityEvent.MaxDetailsLength);

            entity.HasIndex(activity => activity.TimestampUtc);
            entity.HasIndex(activity => new { activity.UserId, activity.TimestampUtc });
            entity.HasIndex(activity => new { activity.Action, activity.TimestampUtc });
        });
    }
}
