namespace PhotoApp.Api.Models;

// One successful upload. Daily upload usage is counted from these records, not from photos,
// so deleting a photo does not give the user back an upload for that day.
// The record is saved in the same database transaction as the photo.
public class UploadHistory
{
    public long Id { get; set; }

    public string UserId { get; set; } = "";

    // The photo that was uploaded. It is kept after the photo is deleted, so there is no foreign key.
    public int PhotoId { get; set; }

    public DateTime UploadedAtUtc { get; set; }
}
