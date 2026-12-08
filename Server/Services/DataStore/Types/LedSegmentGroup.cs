using Server.Helper;

namespace Server.Services.DataStore.Types;

/// <summary>
/// What drives a group's segments. Screen groups are owned by the AmbilightCaptureServer, which writes their LED
/// ranges itself; the orchestrator must then leave those segments completely alone.
/// </summary>
public enum GroupSource
{
    Theme,
    Screen,
}

public class LedSegmentGroup(string Name, List<LedSegment> LedSegments, LedTheme.LedTheme? Theme, ColorRgb? DisplayColor)
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = Name;
    public List<LedSegment> LedSegments { get; } = LedSegments ?? [];
    public LedTheme.LedTheme? Theme { get; set; } = Theme;

    /// <summary>
    /// Theme = the updater paints this group. Screen = the capture server paints it; the updater neither sends
    /// colours nor clears them, and never releases the device's realtime mode.
    /// </summary>
    public GroupSource Source { get; set; } = GroupSource.Theme;

    /// <summary>
    /// Base URL of the AmbilightCaptureServer driving this group, e.g. http://127.0.0.1:7800. It lives on the group
    /// because it is part of that group's configuration - two groups may use different servers.
    /// </summary>
    public string? CaptureServerUrl { get; set; }

    // Last settings this group used for each theme type, keyed by the JSON type discriminator
    // (e.g. "ledThemeDaylight"). Picking a type again in the editor restores them instead of
    // resetting every parameter to its default.
    public Dictionary<string, LedTheme.LedTheme> ThemeStash { get; set; } = [];

    public ColorRgb? DisplayColor { get; set; } = DisplayColor;

    /// <summary>
    /// Whether this group carries configuration worth keeping. Empty groups are dropped when their last segment
    /// leaves, but a group that a user set up must survive that - including a capture-server group, which has no
    /// theme and whose point is the configured address.
    /// </summary>
    public bool IsEdited =>
        DisplayColor != null
        || Theme != null
        || Source != GroupSource.Theme
        || !string.IsNullOrWhiteSpace(CaptureServerUrl);

    public static LedSegmentGroup DefaultGroup => new("Default", [], null, null);
    public static LedSegmentGroup NewGroup => new("New Group", [], null, null);
}