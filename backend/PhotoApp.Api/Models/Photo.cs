using System.Text.Json.Serialization;

namespace PhotoApp.Api.Models;

public class Photo
{
    public int Id { get; set; }

    public string Description { get; set; } = "";

    public string Author { get; set; } = "";

    [JsonIgnore]
    public string? OwnerId { get; set; }

    [JsonIgnore]
    public DateTime? UploadedAtUtc { get; set; }

    [JsonIgnore]
    public string? OriginalFileName { get; set; }

    [JsonIgnore]
    public string? OriginalFormat { get; set; }

    [JsonIgnore]
    public long? OriginalFileSizeBytes { get; set; }

    [JsonIgnore]
    public string? StoredFilePath { get; set; }

    [JsonIgnore]
    public string? StoredFormat { get; set; }

    [JsonIgnore]
    public long? StoredFileSizeBytes { get; set; }

    [JsonIgnore]
    public int? Width { get; set; }

    [JsonIgnore]
    public int? Height { get; set; }
}
