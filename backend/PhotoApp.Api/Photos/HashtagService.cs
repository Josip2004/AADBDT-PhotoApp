using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Photos;

// Saves the links between photos and hashtags. Call these methods inside a database transaction.
public class HashtagService
{
    private readonly AppDbContext _context;

    public HashtagService(AppDbContext context)
    {
        _context = context;
    }

    public async Task AddToPhotoAsync(int photoId, List<string> hashtags)
    {
        if (hashtags.Count == 0)
        {
            return;
        }

        // Two users can add the same new hashtag at once. ON CONFLICT handles that safely,
        // and the sorted order prevents two requests from waiting on each other forever.
        foreach (var hashtag in hashtags)
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""INSERT INTO "Hashtags" ("Name") VALUES ({hashtag}) ON CONFLICT ("Name") DO NOTHING""");
        }

        var hashtagIds = await _context.Hashtags
            .Where(hashtag => hashtags.Contains(hashtag.Name))
            .Select(hashtag => hashtag.Id)
            .ToListAsync();

        _context.PhotoHashtags.AddRange(hashtagIds.Select(id => new PhotoHashtag { PhotoId = photoId, HashtagId = id }));
        await _context.SaveChangesAsync();
    }

    // Removes only the links of this photo. Other photos can still use the same hashtags.
    public async Task ReplaceOnPhotoAsync(int photoId, List<string> hashtags)
    {
        await _context.PhotoHashtags
            .Where(link => link.PhotoId == photoId)
            .ExecuteDeleteAsync();

        await AddToPhotoAsync(photoId, hashtags);
    }
}
