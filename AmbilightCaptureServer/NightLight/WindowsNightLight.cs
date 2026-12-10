using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AmbilightCaptureServer.NightLight;

/// <summary>
/// What the screen is doing to colours right now, from the ambilight's point of view.
///
/// <paramref name="Kelvin"/> is the colour temperature the display is tinted to; 6500 K means no tint at all.
/// </summary>
public readonly record struct NightLightState(
    bool Available,
    bool On,
    int Kelvin,
    bool Previewing,
    string Source,
    string Detail)
{
    public static NightLightState Unavailable(string detail) => new(false, false, 6500, false, "unavailable", detail);

    /// <summary>Effective tint temperature: 6500 when off, so callers need no branch.</summary>
    public int EffectiveKelvin => On ? Kelvin : 6500;

    public override string ToString() =>
        On ? $"on {Kelvin} K ({Source}{(Previewing ? ", preview" : "")})" : $"off ({Source})";
}

/// <summary>
/// Reads Windows Night Light out of the registry.
///
/// Windows applies Night Light **after** the compositor, so neither DXGI Desktop Duplication nor GDI ever see the
/// tint: a captured frame is the untinted desktop. To make the strip match what a person actually sees, the same
/// tint has to be applied to the zone colours, which means knowing (a) whether it is on and (b) how warm it is.
///
/// Both live in CloudStore as Bond CompactBinary v1 payloads:
///
///   ...\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.settings\...
///       inner struct: field 0 enabled, field 10 onSunSchedule, field 20/30 set-hours start/end (hour, minute),
///                     field 40 colour temperature (int16, zigzag varint, 1200..6500 K), field 70 previewing
///   ...\default$windows.data.bluelightreduction.bluelightreductionstate\...
///       inner struct: field 0 present (int32) means "on right now"; absent means off
///
/// There is no separate strength: the Settings app's strength slider *is* the colour temperature, mapped linearly
/// from 6500 K (0 %) to 1200 K (100 %). Verified against a live Windows 11 machine: 2525 K with the slider at
/// ~75 %, set-hours 22:00-07:00.
///
/// Layout per the reverse engineering in https://github.com/kvnxiao/win-nightlight-cli (docs/nightlight-registry-format.md),
/// cross-checked byte for byte against this machine's own blobs.
/// </summary>
public static class WindowsNightLight
{
    private const string SettingsPath =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
        @"default$windows.data.bluelightreduction.settings\windows.data.bluelightreduction.settings";

    private const string StatePath =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
        @"$windows.data.bluelightreduction.bluelightreductionstate";

    private const string StatePathFull =
        @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
        @"default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

    public const int MinKelvin = 1200;
    public const int MaxKelvin = 6500;

    /// <summary>Reads the current state. Never throws: an unreadable registry yields an unavailable state.</summary>
    public static NightLightState Read()
    {
        if (!OperatingSystem.IsWindows())
            return NightLightState.Unavailable("not Windows");

        try
        {
            var settingsBlob = ReadValue(SettingsPath);
            if (settingsBlob is null)
                return NightLightState.Unavailable($"no settings at {SettingsPath}");

            if (!TryInnerPayload(settingsBlob, out var settingsPayload))
                return NightLightState.Unavailable("settings payload not recognised");

            var parsed = ParseSettings(settingsPayload);
            bool on = false;
            var stateBlob = ReadValue(StatePathFull) ?? ReadValue(StatePath);
            if (stateBlob is not null && TryInnerPayload(stateBlob, out var statePayload))
                on = ParseStateOn(statePayload);

            int kelvin = parsed.Kelvin is > 0 ? Math.Clamp(parsed.Kelvin, MinKelvin, MaxKelvin) : MaxKelvin;
            return new NightLightState(
                Available: true,
                On: on || parsed.Previewing,
                Kelvin: kelvin,
                Previewing: parsed.Previewing,
                Source: "windows",
                Detail: parsed.Describe());
        }
        catch (Exception e)
        {
            return NightLightState.Unavailable(e.Message);
        }
    }

    private static byte[]? ReadValue(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key?.GetValue("Data") as byte[];
    }

    /// <summary>
    /// The interesting payload is carried as a Bond `list&lt;int8&gt;` inside the CloudStore envelope, so it can be
    /// located without modelling the whole envelope: a list header followed by element type 0x0E (int8) and a
    /// varint count.
    /// </summary>
    private static bool TryInnerPayload(ReadOnlySpan<byte> blob, out ReadOnlySpan<byte> payload)
    {
        for (int i = 0; i + 2 < blob.Length; i++)
        {
            if ((blob[i] & 0x1F) != 0x0B || blob[i + 1] != 0x0E)
                continue;

            int pos = i + 2;
            if (!BondCursor.TryReadVarint(blob, ref pos, out long count) || count <= 0 || pos + count > blob.Length)
                continue;

            payload = blob.Slice(pos, (int)count);
            return true;
        }

        payload = default;
        return false;
    }

    private readonly record struct Settings(bool Enabled, bool OnSunSchedule, int Kelvin, bool Previewing, string StartEnd)
    {
        public string Describe() =>
            (Enabled ? "schedule on" : "schedule off") + $", {StartEnd}, {Kelvin} K";
    }

    private static Settings ParseSettings(ReadOnlySpan<byte> payload)
    {
        bool enabled = false, onSun = true, previewing = false;
        int kelvin = MaxKelvin;
        string start = "?", end = "?";

        var cursor = new BondCursor(payload);
        while (cursor.TryNext(out int field, out int type))
        {
            if (type == BondType.Stop)
                break;

            switch (field)
            {
                case 0 when type == BondType.Bool:
                    enabled = cursor.ReadBool();
                    break;
                case 10 when type == BondType.Bool:
                    onSun = cursor.ReadBool();
                    break;
                case 20 when type == BondType.Struct:
                    start = cursor.ReadTimeBlock();
                    break;
                case 30 when type == BondType.Struct:
                    end = cursor.ReadTimeBlock();
                    break;
                case 40 when type is BondType.Int16 or BondType.Int32 or BondType.Int64:
                    kelvin = (int)cursor.ReadZigZag();
                    break;
                case 70 when type == BondType.Bool:
                    previewing = cursor.ReadBool();
                    break;
                default:
                    cursor.Skip(type);
                    break;
            }
        }

        return new Settings(enabled, onSun, kelvin, previewing, onSun ? "sunset to sunrise" : $"{start}-{end}");
    }

    /// <summary>Field 0 present (an int32, value 0) means Night Light is on right now.</summary>
    private static bool ParseStateOn(ReadOnlySpan<byte> payload)
    {
        var cursor = new BondCursor(payload);
        while (cursor.TryNext(out int field, out int type))
        {
            if (type == BondType.Stop)
                break;

            if (field == 0 && type is BondType.Int32 or BondType.Int16 or BondType.Int8)
                return true;

            cursor.Skip(type);
        }

        return false;
    }
}

internal static class BondType
{
    public const int Stop = 0;
    public const int Bool = 2;
    public const int UInt64 = 6;
    public const int Struct = 10;
    public const int List = 11;
    public const int Double = 12;
    public const int Float = 13;
    public const int Int8 = 14;
    public const int Int16 = 15;
    public const int Int32 = 16;
    public const int Int64 = 17;
    public const int String = 18;
}

/// <summary>
/// Just enough of Bond CompactBinary v1 to walk the Night Light payloads.
///
/// Header byte: bit 0x40 set means the field id is the next byte and the type is the low six bits; otherwise the
/// type is the low five bits and the field id is the top three.
/// </summary>
internal ref struct BondCursor
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public BondCursor(ReadOnlySpan<byte> data)
    {
        _data = data;
        // Skip the inner marshaled header ("CB", version 1, 0x00) when present.
        _pos = data.Length >= 4 && data[0] == 0x43 && data[1] == 0x42 && data[2] == 0x01 ? 4 : 0;
    }

    public bool TryNext(out int field, out int type)
    {
        field = 0;
        type = BondType.Stop;

        if (_pos >= _data.Length)
            return false;

        byte header = _data[_pos];
        if ((header & 0x40) != 0)
        {
            type = header & 0x3F;
            if (_pos + 1 >= _data.Length)
                return false;

            field = _data[_pos + 1];
            _pos += 2;
        }
        else
        {
            type = header & 0x1F;
            field = header >> 5;
            _pos += 1;
        }

        return true;
    }

    public bool ReadBool() => _pos < _data.Length && _data[_pos++] != 0;

    public long ReadZigZag()
    {
        long raw = ReadVarint();
        return (raw >> 1) ^ -(raw & 1);
    }

    public long ReadVarint()
    {
        long value = 0;
        int shift = 0;
        while (_pos < _data.Length)
        {
            byte b = _data[_pos++];
            value |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                break;

            shift += 7;
            if (shift > 63)
                break;
        }

        return value;
    }

    public string ReadTimeBlock()
    {
        int hour = 0, minute = 0;
        while (TryNext(out int field, out int type))
        {
            if (type == BondType.Stop)
                break;

            if (type == BondType.Int8)
            {
                int value = _pos < _data.Length ? _data[_pos++] : 0;
                if (field == 0) hour = value;
                else if (field == 1) minute = value;
            }
            else
            {
                Skip(type);
            }
        }

        return $"{hour:00}:{minute:00}";
    }

    public void Skip(int type)
    {
        switch (type)
        {
            case BondType.Bool:
            case BondType.Int8:
                _pos += 1;
                break;

            case BondType.List:
            {
                if (_pos >= _data.Length)
                    return;

                byte elementType = _data[_pos++];
                long count = ReadVarint();
                for (long i = 0; i < count && _pos < _data.Length; i++)
                    Skip(elementType);
                break;
            }

            case BondType.Struct:
                while (TryNext(out _, out int nested))
                {
                    if (nested == BondType.Stop)
                        break;

                    Skip(nested);
                }
                break;

            case BondType.Double:
                _pos += 8;
                break;

            case BondType.Float:
                _pos += 4;
                break;

            case BondType.String:
            case BondType.Int16:
            case BondType.Int32:
            case BondType.Int64:
            case BondType.UInt64:
                ReadVarint();
                break;

            default:
                // Unknown type: stop walking rather than misinterpret the rest of the payload.
                _pos = _data.Length;
                break;
        }
    }

    public static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out long value)
    {
        value = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            value |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return true;

            shift += 7;
            if (shift > 63)
                return false;
        }

        return false;
    }
}
