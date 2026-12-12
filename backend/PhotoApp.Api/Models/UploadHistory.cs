namespace PhotoApp.Api.Models;

public class UploadHistory
{
    public long Id { get; set; }

    public string UserId { get; set; } = "";

    public int PhotoId { get; set; }

    public DateTime UploadedAtUtc { get; set; }
}
