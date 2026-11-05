using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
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
    }
}
