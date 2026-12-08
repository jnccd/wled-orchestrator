using System.Text.Json;

namespace AmbilightCaptureServer;

/// <summary>
/// Persists the zone table next to the executable as <c>zones.json</c>.
///
/// Without this the edited layout only lived in memory: a restart fell back to the CLI zone file or the generated
/// ring, so every restart silently threw away the mapping work. Writes go through a temp file and a rename, so a
/// crash mid-write cannot leave a truncated file behind.
/// </summary>
public static class ZoneStore
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "zones.json");

    public static ZoneSet? Load()
    {
        try
        {
            if (!File.Exists(Path))
                return null;
            return JsonSerializer.Deserialize<ZoneSet>(File.ReadAllText(Path), Options);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(ZoneSet set)
    {
        try
        {
            string temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(set, Options));
            File.Move(temp, Path, overwrite: true);
        }
        catch
        {
            // Persistence is best-effort: the capture loop must keep running even if the disk is not writable.
        }
    }
}
