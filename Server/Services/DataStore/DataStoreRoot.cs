using Server.Services.DataStore.Types;

namespace Server.Services.DataStore;

public class DataStoreRoot
{
    public bool Activated { get; set; }

    /// <summary>
    /// When enabled, dim scenes are split into lifted colors plus a lower global WLED brightness, so
    /// their hue survives instead of collapsing into the near-black end of the gamma table (a dim
    /// orange rendering as rgb(1,0,0) red). Can be toggled at runtime; the update loop switches modes
    /// safely (see UpdaterService).
    /// </summary>
    public bool ConsolidateDimmingIntoBrightness { get; set; } = true;


    public List<LedSegmentGroup> Groups { get; set; }

    public DataStoreRoot()
    {
        Groups = [];
    }
}