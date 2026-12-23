using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Server.Helper;
using Server.Services.DataStore;
using Server.Services.DataStore.Types;
using Server.Services.LedTheme;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace Server.Endpoints.Controllers;

[ApiController]
[Route("/state/groups")]
public class GroupController : ControllerBase
{
    [HttpDelete("{groupId}")]
    public IResult DeleteGroup(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId)
    {
        lock (dataStore.lockject)
        {
            if (dataStore.Data.Groups.Count == 1)
                return Results.BadRequest("This is the last group!");
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");
            if (group.LedSegments.Count > 0)
                return Results.BadRequest("The group is not empty!");

            dataStore.Data.Groups.Remove(group);

            dataStore.Save();
        }

        return Results.NoContent();
    }

    /// <summary>
    /// Duplicates a group: its settings (theme, theme stash, source, capture server, display color) are
    /// deep copied, but not its segments. Segments are physical WLED ranges and can only be driven by
    /// one group, so the copy starts empty; segments can be moved to it afterwards.
    /// </summary>
    /// <returns>The new group's id.</returns>
    [HttpPost("{groupId}/duplicate")]
    [ProducesResponseType(typeof(string), 200)]
    public IResult DuplicateGroup(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId)
    {
        lock (dataStore.lockject)
        {
            if (!Guid.TryParse(groupId, out Guid groupGuid))
                return Results.BadRequest("Wrong Guid!");
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == groupGuid);
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");

            var copy = new LedSegmentGroup(
                GetCopyName(group.Name, dataStore.Data.Groups),
                [],
                DeepCloneTheme(group.Theme),
                group.DisplayColor)
            {
                Source = group.Source,
                CaptureServerUrl = group.CaptureServerUrl,
                ThemeStash = group.ThemeStash.ToDictionary(x => x.Key, x => DeepCloneTheme(x.Value)!),
            };

            // Right after the original, so the copy shows up next to it instead of at the end of the row.
            dataStore.Data.Groups.Insert(dataStore.Data.Groups.IndexOf(group) + 1, copy);

            dataStore.Save();

            return Results.Json(copy.Id.ToString());
        }
    }

    [HttpPut("{groupId}/name")]
    public IResult Rename(
            [FromServices] DataStoreService dataStore,
            [Required] string groupId,
            [Required] string newName)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");

            group.Name = newName;

            dataStore.Save();
        }

        return Results.Accepted();
    }

    [HttpPut("{groupId}/theme")]
    public IResult PutTheme(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [FromBody] LedTheme? newTheme)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");

            // Switching type (or clearing the theme) must not throw the old parameters away: keep the
            // last theme of the type being left, so picking that type again restores it.
            if (group.Theme != null && group.Theme.GetType() != newTheme?.GetType())
                group.ThemeStash[GetThemeTypeKey(group.Theme)] = group.Theme;

            // newTheme == null clears the theme; a group without a theme is a valid state (e.g. a
            // newly created group), and the theme editor already renders "None" for it.
            group.Theme = newTheme;

            dataStore.Save();
        }

        return Results.Accepted();
    }

    /// <summary>
    /// Switches what drives the group. Screen hands its segments over to the AmbilightCaptureServer: the updater
    /// stops sending colours, stops clearing them, and never releases the device's realtime mode.
    /// </summary>
    [HttpPut("{groupId}/source")]
    public IResult PutSource(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [FromBody] GroupSource source)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");

            group.Source = source;

            // A screen group must not also be painted by a theme, or both writers would drive the same LEDs.
            if (source == GroupSource.Screen)
                group.Theme = null;

            dataStore.Save();
        }

        return Results.Accepted();
    }

    /// <summary>Sets the capture server a screen group is driven by (null clears it).</summary>
    [HttpPut("{groupId}/captureserver")]
    public IResult PutCaptureServer(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [FromBody] string? url)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");

            group.CaptureServerUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
            dataStore.Save();
        }

        return Results.Accepted();
    }

    [HttpGet("{groupId}/theme-preview")]
    [ProducesResponseType(typeof(string), 200, "image/png")]
    public IActionResult GetThemePreview(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId)
    {
        Image<Rgba32> image;

        lock (dataStore.lockject)
        {
            if (!Guid.TryParse(groupId, out Guid groupGuid))
                return BadRequest("Wrong Guid!");

            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == groupGuid);
            if (group == null)
                return NotFound("The GroupId was not found in any groups!");

            if (group.Theme == null)
                return NotFound("The group does not have a theme!");

            var testState = group.Theme.GetNewState(new(new(2000, 1, 1, 0, 0, 0)));

            if (testState == null)
                return NotFound("Cant get state from theme!");

            image = new(testState.Colors.Length, testState.Colors.Length * 16 / 9);
            image.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < accessor.Height; y++)
                {
                    Span<Rgba32> pixelRow = accessor.GetRowSpan(y);

                    var state = group.Theme.GetPreviewState(accessor.Height, y);
                    var colors = state!.Colors.Select(x => x.HsvToRgb()).ToArray();

                    for (int x = 0; x < pixelRow.Length; x++)
                    {
                        ref Rgba32 pixel = ref pixelRow[x];
                        pixel.R = colors[x].R;
                        pixel.G = colors[x].G;
                        pixel.B = colors[x].B;
                        pixel.A = 255;
                    }
                }
            });
        }

        return Ok(image.ToBase64String(PngFormat.Instance));
    }

    [HttpPost("{groupId}/theme/modifiers")]
    public IResult PostThemeModifier(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [Required] LedThemeModifier newModifier,
        int? index)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");
            if (group.Theme == null)
                return Results.NotFound("The groups theme is not set!");

            if (index == null)
                group.Theme.Modifiers.Add(newModifier);
            else
                group.Theme.Modifiers.Insert(Math.Clamp(index.Value, 0, group.Theme.Modifiers.Count), newModifier);

            dataStore.Save();
        }

        return Results.Accepted();
    }

    [HttpPost("{groupId}/theme/modifiers/{modifierId}/copy")]
    public IResult CopyThemeModifier(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [Required] string modifierId)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");
            if (group.Theme == null)
                return Results.NotFound("The groups theme is not set!");

            var (modifier, modifierIndex) = group.Theme.Modifiers.WithIndex().FirstOrDefault(x => x.item.Id == Guid.Parse(modifierId));
            if (modifier == null)
                return Results.NotFound("The ModifierId was not found in the modifier list!");

            group.Theme.Modifiers.Insert(modifierIndex, (LedThemeModifier)modifier.Clone());

            dataStore.Save();
        }

        return Results.Accepted();
    }

    [HttpPut("{groupId}/theme/modifiers/{modifierId}")]
    public IResult PutThemeModifier(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [Required] string modifierId,
        [Required] LedThemeModifier newModifier)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");
            if (group.Theme == null)
                return Results.NotFound("The groups theme is not set!");

            var (modifier, modifierIndex) = group.Theme.Modifiers.WithIndex().FirstOrDefault(x => x.item.Id == Guid.Parse(modifierId));
            if (modifier == null)
                return Results.NotFound("The ModifierId was not found in the modifier list!");

            group.Theme.Modifiers[modifierIndex] = newModifier;

            dataStore.Save();
        }

        return Results.Accepted();
    }

    [HttpDelete("{groupId}/theme/modifiers/{modifierId}")]
    public IResult DeleteThemeModifier(
        [FromServices] DataStoreService dataStore,
        [Required] string groupId,
        [Required] string modifierId)
    {
        lock (dataStore.lockject)
        {
            var group = dataStore.Data.Groups.FirstOrDefault(x => x.Id == Guid.Parse(groupId));
            if (group == null)
                return Results.NotFound("The GroupId was not found in any groups!");
            if (group.Theme == null)
                return Results.NotFound("The groups theme is not set!");

            var (modifier, modifierIndex) = group.Theme.Modifiers.WithIndex().FirstOrDefault(x => x.item.Id == Guid.Parse(modifierId));
            if (modifier == null)
                return Results.NotFound("The ModifierId was not found in the modifier list!");

            group.Theme.Modifiers.RemoveAt(modifierIndex);

            dataStore.Save();
        }

        return Results.Accepted();
    }

    // JSON type discriminator of a theme (e.g. "ledThemeDaylight"): the key /theme-types reports to
    // the frontend, and the key its settings are stashed under.
    static string GetThemeTypeKey(LedTheme theme) =>
        typeof(LedTheme).GetCustomAttributes<JsonDerivedTypeAttribute>()
            .FirstOrDefault(attr => attr.DerivedType == theme.GetType())?.TypeDiscriminator as string
        ?? theme.GetType().Name;

    /// <summary>
    /// Copy of a theme that shares no mutable state with the original (theme and modifier ids are fresh).
    /// The theme types are polymorphic with per-type settings, so a JSON round trip is the deep copy that
    /// keeps every derived property without listing the theme types by hand.
    /// </summary>
    static LedTheme? DeepCloneTheme(LedTheme? theme)
    {
        if (theme == null)
            return null;

        var json = JsonSerializer.Serialize(theme);
        var clone = JsonSerializer.Deserialize<LedTheme>(json)
            ?? throw new InvalidOperationException("Cloning the theme returned null.");

        clone.Id = Guid.NewGuid();
        foreach (var modifier in clone.Modifiers)
            modifier.Id = Guid.NewGuid();

        return clone;
    }

    static string GetCopyName(string name, IEnumerable<LedSegmentGroup> groups)
    {
        var taken = groups.Select(x => x.Name).ToHashSet();
        var copyName = name + " (copy)";
        for (var i = 2; taken.Contains(copyName); i++)
            copyName = $"{name} (copy {i})";
        return copyName;
    }
}
