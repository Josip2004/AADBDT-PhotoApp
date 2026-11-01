namespace PhotoApp.Api;

// Simple data model that describes one photo.
// Later this will come from the PostgreSQL database instead of hardcoded values.
public class Photo
{
    public int Id { get; set; }

    public string Description { get; set; } = "";

    public string Author { get; set; } = "";
}
