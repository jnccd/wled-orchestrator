using Server.Services.DataStore.Types;

namespace Server.Services.DataStore;

public class DataStoreRoot
{
    public bool Activated { get; set; }

    /// <summary>Base URL of the AmbilightCaptureServer, e.g. http://127.0.0.1:7800. Null disables screen groups.</summary>
    public string? CaptureServerUrl { get; set; }
    public List<LedSegmentGroup> Groups { get; set; }

    public DataStoreRoot()
    {
        Groups = [];
    }
}