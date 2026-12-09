using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace T3Watcher;

internal sealed record ThemeSnapshot(string Name, bool IsDark, IReadOnlyDictionary<string, string> Colors);

internal static class LocalTheme
{
    private const string ThemeKey = "t3code:theme";
    private const string ModeKey = "t3code:theme-appearance-mode";
    private const string FollowSystemKey = "t3code:theme-follow-system";
    private const string HalvesKey = "t3code:theme-halves:v1";
    private const string CustomKey = "t3code:themes:v1";
    private const string CachedThemesKey = "t3code:environment-themes:v1";

    private static readonly (string Brush, string Role)[] Roles =
    [
        ("CanvasBrush", "canvas"),
        ("PanelBrush", "sidebar"),
        ("TextBrush", "text"),
        ("MutedBrush", "mutedForeground"),
        ("BorderBrush", "border"),
        ("ControlBrush", "toolbarControl"),
        ("AccentBrush", "accent"),
        ("AccentSurfaceBrush", "accentSurface")
    ];

    private sealed record Palette(
        string Name,
        string DefaultMode,
        Dictionary<string, string>? Light,
        Dictionary<string, string>? Dark)
    {
        public Dictionary<string, string>? For(string mode) => mode == "dark" ? Dark : Light;
    }

    /*
     * Built-in color roles derived from T3 Code v0.1.13.
     * https://github.com/pingdotgg/t3code/blob/v0.1.13/packages/shared/src/themePalettes.ts
     *
     * MIT License
     *
     * Copyright (c) 2026 T3 Tools Inc.
     *
     * Permission is hereby granted, free of charge, to any person obtaining a copy
     * of this software and associated documentation files (the "Software"), to deal
     * in the Software without restriction, including without limitation the rights
     * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
     * copies of the Software, and to permit persons to whom the Software is
     * furnished to do so, subject to the following conditions:
     *
     * The above copyright notice and this permission notice shall be included in all
     * copies or substantial portions of the Software.
     *
     * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
     * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
     * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
     * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
     * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
     * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
     * SOFTWARE.
     */
    private static readonly Dictionary<string, Palette> BuiltInThemes = new(StringComparer.Ordinal)
    {
        ["t3-code"] = new("T3 Code", "light",
            Brushes(
                "#fcfcfc", "#fafafa", "#27272a", "#71717b",
                "#e4e4e7", "#ffffff", "#1b4ed8", "#f4f4f5"),
            Brushes(
                "#000000", "#000000", "#f5f5f5", "#818181",
                "#191919", "#111111", "#346bf1", "#141414")),
        ["t3-chat"] = new("T3 Chat", "light",
            Brushes(
                "oklch(0.982446 0.010114 325.653)", "oklch(0.928886 0.031178 322.592)", "oklch(0.325698 0.116116 325.037)", "oklch(0.428932 0.163929 354.332)",
                "oklch(0.923531 0.021247 328.096)", "oklch(0.939552 0.024286 321.664)", "oklch(0.591646 0.217985 0.584)", "oklch(0.939552 0.024286 321.664)"),
            Brushes(
                "oklch(0.22813 0.020366 307.469)", "oklch(0.185778 0.019368 322.159)", "oklch(0.980735 0.004092 301.426)", "oklch(0.880303 0.03077 342.696)",
                "oklch(0.266943 0.015262 302.425)", "oklch(0.313674 0.030572 310.061)", "oklch(0.460685 0.185347 4.099)", "oklch(0.364912 0.050794 308.491)")),
        ["grove"] = new("Grove", "light",
            Brushes(
                "oklch(0.972369 0.005497 157.15)", "oklch(0.936464 0.014601 163.554)", "oklch(0.222003 0.03479 328.979)", "oklch(0.527266 0.012309 320.683)",
                "oklch(0.864831 0.01312 167.255)", "oklch(0.936464 0.014601 163.554)", "oklch(0.523295 0.112292 158.089)", "oklch(0.909438 0.021521 164.612)"),
            Brushes(
                "oklch(0.260865 0.02152 162.75)", "oklch(0.309925 0.032827 160.944)", "oklch(0.990339 0.008411 325.64)", "oklch(0.715427 0.010896 171.428)",
                "oklch(0.457475 0.044046 160.971)", "oklch(0.380487 0.048313 159.608)", "oklch(0.796228 0.133058 157.319)", "oklch(0.437021 0.060312 158.962)")),
        ["ocean"] = new("Ocean", "light",
            Brushes(
                "oklch(0.974199 0.002856 241.597)", "oklch(0.939254 0.01193 241.729)", "oklch(0.222003 0.03479 328.979)", "oklch(0.528741 0.01828 313.823)",
                "oklch(0.867646 0.013482 252.362)", "oklch(0.939254 0.01193 241.729)", "oklch(0.536684 0.120219 247.01)", "oklch(0.91295 0.018827 241.836)"),
            Brushes(
                "oklch(0.242641 0.024125 250.573)", "oklch(0.290387 0.032043 247.274)", "oklch(0.990339 0.008411 325.64)", "oklch(0.691936 0.016294 261.588)",
                "oklch(0.438653 0.039496 245.44)", "oklch(0.358725 0.043145 244.911)", "oklch(0.758933 0.105833 241.548)", "oklch(0.413315 0.051874 243.855)")),
        ["ember"] = new("Ember", "light",
            Brushes(
                "oklch(0.976527 0.002685 60.725)", "oklch(0.942267 0.01151 50.785)", "oklch(0.222003 0.03479 328.979)", "oklch(0.530413 0.018453 341.181)",
                "oklch(0.870631 0.013204 39.431)", "oklch(0.942267 0.01151 50.785)", "oklch(0.552831 0.129438 44.656)", "oklch(0.916502 0.01832 49.597)"),
            Brushes(
                "oklch(0.245899 0.019144 42.044)", "oklch(0.293349 0.029554 46.882)", "oklch(0.990339 0.008411 325.64)", "oklch(0.692479 0.015227 30.963)",
                "oklch(0.44099 0.040202 48.807)", "oklch(0.361499 0.044052 49.515)", "oklch(0.762174 0.124117 52.082)", "oklch(0.416048 0.055354 50.484)")),
        ["iris"] = new("Iris", "light",
            Brushes(
                "oklch(0.976531 0.003855 303.226)", "oklch(0.941387 0.014687 300.474)", "oklch(0.222003 0.03479 328.979)", "oklch(0.529955 0.022319 321.556)",
                "oklch(0.869608 0.018226 303.859)", "oklch(0.941387 0.014687 300.474)", "oklch(0.525348 0.15373 294.176)", "oklch(0.914882 0.022965 299.986)"),
            Brushes(
                "oklch(0.225975 0.031062 293.741)", "oklch(0.266743 0.044689 294.138)", "oklch(0.990339 0.008411 325.64)", "oklch(0.663321 0.025932 301.862)",
                "oklch(0.40874 0.058536 295.893)", "oklch(0.325405 0.063614 294.23)", "oklch(0.671712 0.169136 293.929)", "oklch(0.372436 0.07841 294.204)")),
    };

    public static ThemeSnapshot Fallback() => Snapshot(BuiltInThemes["ocean"], "dark");

    internal static string StorageDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "t3code-v2", "Local Storage", "leveldb");

    public static ThemeSnapshot Read()
    {
        try
        {
            return Resolve(new ThemeStorage().Read(StorageDirectory));
        }
        catch (InvalidDataException ex)
        {
            // The desktop is free to update the store while we read. Keep the last displayed
            // theme and let the next refresh read again if the storage snapshot is unavailable.
            throw new IOException("T3 Code theme preferences are not readable.", ex);
        }
    }

    private static ThemeSnapshot Resolve(IReadOnlyDictionary<string, string?> preferences)
    {
        string preference = preferences.GetValueOrDefault(ThemeKey) ?? "system";
        Palette? selected = FindPalette(preference, preferences);
        if (selected is null && preference is not ("light" or "dark" or "system"))
            preference = "system";

        string? mode = preferences.GetValueOrDefault(ModeKey);
        if (mode is not ("light" or "dark" or "system"))
        {
            bool followSystem = preferences.GetValueOrDefault(FollowSystemKey) switch
            {
                "true" => true,
                "false" => false,
                _ => preference == "system"
            };
            mode = followSystem ? "system" : preference switch
            {
                "dark" or "t3-chat-dark" => "dark",
                "light" => "light",
                _ => selected?.DefaultMode ?? "light"
            };
        }
        if (mode == "system")
            mode = GetSystemMode();

        using var halves = ReadThemeJson(preferences.GetValueOrDefault(HalvesKey));
        if (halves is not null && ReadString(halves.RootElement, mode) is { } halfId &&
            FindPalette(halfId, preferences) is { } half && half.For(mode) is not null)
            selected = half;

        selected ??= BuiltInThemes["t3-code"];
        if (selected.For(mode) is null)
            mode = selected.DefaultMode;

        return Snapshot(selected, mode);
    }

    private static string GetSystemMode() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0 ? "dark" : "light";

    private static Palette? FindPalette(string id, IReadOnlyDictionary<string, string?> preferences)
    {
        id = id switch
        {
            "t3-chat-dark" => "t3-chat",
            "t3-grove" => "grove",
            "t3-ocean" => "ocean",
            "t3-ember" => "ember",
            "t3-iris" => "iris",
            _ => id
        };
        if (BuiltInThemes.TryGetValue(id, out var builtIn))
            return builtIn;

        if (id is "light" or "dark" or "system")
            return null;

        foreach (string key in new[] { CustomKey, CachedThemesKey })
        {
            using var document = ReadThemeJson(preferences.GetValueOrDefault(key));
            if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var theme in document.RootElement.EnumerateArray())
            {
                string? mode = ReadString(theme, "appearance");
                if (ReadString(theme, "id") != id || mode is not ("light" or "dark"))
                    continue;
                string? name = ReadString(theme, "label")?.Trim();
                if (name is null || name.Length is 0 or > 48 ||
                    ReadBrushes(Property(theme, "colors"), mode) is not { } colors)
                    continue;
                var variants = Property(theme, "variants");
                return new Palette(name, mode,
                    mode == "light" ? colors : ReadBrushes(Property(variants, "light"), "light"),
                    mode == "dark" ? colors : ReadBrushes(Property(variants, "dark"), "dark"));
            }
        }
        return null;
    }

    private static JsonDocument? ReadThemeJson(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return null;

        try
        {
            return JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property)
            ? property : default;

    private static string? ReadString(JsonElement element, string key)
    {
        var property = Property(element, key);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static Dictionary<string, string>? ReadBrushes(JsonElement colors, string mode)
    {
        if (colors.ValueKind != JsonValueKind.Object)
            return null;
        var result = new Dictionary<string, string>(BuiltInThemes["t3-chat"].For(mode)!, StringComparer.Ordinal);
        foreach (var (brush, role) in Roles)
        {
            if (ReadString(colors, role) is { } raw && CssBrush(raw) is { } color)
                result[brush] = color;
        }
        return result;
    }

    private static Dictionary<string, string> Brushes(params string[] values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < Roles.Length; i++)
            result.Add(Roles[i].Brush, CssBrush(values[i]) ?? throw new InvalidDataException("Invalid built-in theme."));
        return result;
    }

    private static ThemeSnapshot Snapshot(Palette palette, string mode)
    {
        var colors = new Dictionary<string, string>(BuiltInThemes["t3-code"].For(mode)!, StringComparer.Ordinal);
        if (palette.For(mode) is { } selectedColors)
        {
            foreach (var (role, value) in selectedColors)
                colors[role] = value;
        }
        colors["SuccessBrush"] = mode == "dark" ? "#34D399" : "#047857";
        colors["FailureBrush"] = mode == "dark" ? "#FCA5A5" : "#9D2339";
        return new(palette.Name, mode == "dark", colors);
    }

    private static string? CssBrush(string raw)
    {
        string value = raw.Trim();
        if (value.StartsWith('#') && value.Length is 4 or 5 or 7 or 9)
        {
            string hex = value[1..];
            if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
                return null;
            if (hex.Length is 3 or 4)
            {
                var expanded = new StringBuilder(hex.Length * 2);
                foreach (char digit in hex)
                    expanded.Append(digit, 2);
                hex = expanded.ToString();
            }
            return hex.Length == 8 ? "#" + hex[6..] + hex[..6] : "#" + hex;
        }

        if (!value.StartsWith("oklch(", StringComparison.OrdinalIgnoreCase) || !value.EndsWith(')'))
            return null;

        string[] parts = value[6..^1].Replace("/", " / ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (3 or 5) || !Number(parts[0], 1, out double lightness) ||
            !Number(parts[1], 0.4, out double chroma) || !Number(parts[2], 360, out double hue))
            return null;
        double alpha = 1;
        if (parts.Length == 5 && (parts[3] != "/" || !Number(parts[4], 1, out alpha)))
            return null;

        double a = chroma * Math.Cos(hue * Math.PI / 180);
        double b = chroma * Math.Sin(hue * Math.PI / 180);
        double l = Math.Pow(lightness + 0.3963377774 * a + 0.2158037573 * b, 3);
        double m = Math.Pow(lightness - 0.1055613458 * a - 0.0638541728 * b, 3);
        double s = Math.Pow(lightness - 0.0894841775 * a - 1.2914855480 * b, 3);
        int red = Srgb(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s);
        int green = Srgb(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s);
        int blue = Srgb(-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
        return $"#{Octet(alpha):X2}{red:X2}{green:X2}{blue:X2}";
    }

    private static bool Number(string token, double percentScale, out double value)
    {
        if (token.EndsWith('%'))
        {
            if (double.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                value = value * percentScale / 100;
                return double.IsFinite(value);
            }
            return false;
        }

        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value);
    }

    private static int Srgb(double linear) =>
        Octet(linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055);

    private static int Octet(double channel) => (int)Math.Round(Math.Clamp(channel, 0, 1) * 255);

    // Chromium stores localStorage in LevelDB. Use a shared, read-only snapshot of the
    // active tables and logs. Match raw keys before decoding values in this database.
    private sealed class ThemeStorage
    {
        private const int LogBlockSize = 32 * 1024;
        private const int LogHeaderSize = 7;
        private const int TableFooterSize = 48;
        private const ulong TableMagic = 0xdb4775248b80fb57;

        private static readonly byte[] StoragePrefix = Encoding.ASCII.GetBytes("_t3code://app\0");
        private static readonly string[] AllowedKeys =
            [ThemeKey, ModeKey, FollowSystemKey, HalvesKey, CustomKey, CachedThemesKey];
        private static readonly (string Name, byte[] Latin1, byte[] Utf16)[] EncodedKeys =
            Array.ConvertAll(AllowedKeys, name => (
                name,
                StorageKey(name, 1, Encoding.Latin1),
                StorageKey(name, 0, Encoding.Unicode)));

        private readonly Dictionary<string, (ulong Sequence, string? Value)> latest = new(StringComparer.Ordinal);

        public Dictionary<string, string?> Read(string directory)
        {
            string current = Path.Combine(directory, "CURRENT");
            string manifestName = Encoding.ASCII.GetString(ReadShared(current)).Trim();
            if (!manifestName.StartsWith("MANIFEST-", StringComparison.Ordinal) ||
                !ulong.TryParse(manifestName.AsSpan(9), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException("Invalid LevelDB manifest name.");

            string manifestPath = Path.Combine(directory, manifestName);
            byte[] manifest = ReadShared(manifestPath);
            var liveTables = new HashSet<ulong>();
            ulong log = 0, previousLog = 0;
            VisitLog(manifest, edit =>
            {
                var fields = new Reader(edit);
                while (!fields.Done)
                {
                    switch (fields.Varint())
                    {
                        case 1:
                            fields.SizedBytes();
                            break;
                        case 2:
                            log = fields.Varint();
                            break;
                        case 3:
                        case 4:
                            fields.Varint();
                            break;
                        case 5:
                            fields.Varint();
                            fields.SizedBytes();
                            break;
                        case 6:
                            fields.Varint();
                            liveTables.Remove(fields.Varint());
                            break;
                        case 7:
                            fields.Varint();
                            liveTables.Add(fields.Varint());
                            fields.Varint();
                            fields.SizedBytes();
                            fields.SizedBytes();
                            break;
                        case 9:
                            previousLog = fields.Varint();
                            break;
                        default:
                            throw new InvalidDataException("Unsupported LevelDB manifest field.");
                    }
                }
            });

            foreach (ulong fileNumber in liveTables)
            {
                string stem = FileName(fileNumber);
                string tablePath = Path.Combine(directory, stem + ".ldb");
                if (!File.Exists(tablePath))
                    tablePath = Path.Combine(directory, stem + ".sst");
                ReadTable(ReadShared(tablePath));
            }

            foreach (string file in Directory.EnumerateFiles(directory, "*.log"))
            {
                if (ulong.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None,
                        CultureInfo.InvariantCulture, out ulong number) &&
                    (number >= log || number == previousLog))
                    VisitLog(ReadShared(file), ReadWriteBatch);
            }
            if (new FileInfo(manifestPath).Length != manifest.Length ||
                !manifestName.Equals(Encoding.ASCII.GetString(ReadShared(current)).Trim(), StringComparison.Ordinal))
                throw new IOException("T3 Code theme storage changed during the read.");

            var result = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (key, entry) in latest)
                result.Add(key, entry.Value);
            return result;
        }

        private static string FileName(ulong number) => number.ToString("D6", CultureInfo.InvariantCulture);

        private static byte[] StorageKey(string name, byte marker, Encoding encoding)
        {
            byte[] encoded = encoding.GetBytes(name);
            byte[] bytes = new byte[StoragePrefix.Length + 1 + encoded.Length];
            StoragePrefix.CopyTo(bytes, 0);
            bytes[StoragePrefix.Length] = marker;
            encoded.CopyTo(bytes, StoragePrefix.Length + 1);
            return bytes;
        }

        private static byte[] ReadShared(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int length = ToLength((ulong)file.Length);
            byte[] buffer = new byte[length];
            file.ReadExactly(buffer);
            return buffer;
        }

        private void ReadTable(byte[] bytes)
        {
            if (bytes.Length < TableFooterSize || BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(bytes.Length - 8)) != TableMagic)
                throw new InvalidDataException("Invalid LevelDB table footer.");

            var footer = new Reader(bytes.AsSpan(bytes.Length - TableFooterSize, TableFooterSize - 8));
            footer.Varint();
            footer.Varint();
            var index = new BlockHandle(ToLength(footer.Varint()), ToLength(footer.Varint()));
            VisitBlock(ReadBlock(bytes, index), (key, handleBytes) =>
            {
                var handle = new Reader(handleBytes);
                var data = new BlockHandle(ToLength(handle.Varint()), ToLength(handle.Varint()));
                VisitBlock(ReadBlock(bytes, data), (entry, value) =>
                {
                    if (entry.Length < 8)
                        throw new InvalidDataException("Invalid LevelDB table key.");
                    ulong trailer = BinaryPrimitives.ReadUInt64LittleEndian(entry[^8..]);
                    Save(entry[..^8], value, trailer >> 8, (byte)trailer);
                });
            });
        }

        private void ReadWriteBatch(ReadOnlySpan<byte> record)
        {
            var reader = new Reader(record);
            ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(reader.Take(8));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(reader.Take(4));
            for (uint i = 0; i < count; i++)
            {
                byte kind = reader.Byte();
                var key = reader.SizedBytes();
                var value = kind switch
                {
                    0 => ReadOnlySpan<byte>.Empty,
                    1 => reader.SizedBytes(),
                    _ => throw new InvalidDataException("Invalid LevelDB write batch.")
                };
                Save(key, value, sequence + i, kind);
            }
            if (!reader.Done)
                throw new InvalidDataException("Invalid LevelDB write batch length.");
        }

        private void Save(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, ulong sequence, byte kind)
        {
            if (!key.StartsWith(StoragePrefix))
                return;

            foreach (var (name, latin1, utf16) in EncodedKeys)
            {
                if (!key.SequenceEqual(latin1) && !key.SequenceEqual(utf16))
                    continue;

                if (latest.TryGetValue(name, out var entry) && sequence <= entry.Sequence)
                    return;

                latest[name] = (sequence, kind switch
                {
                    0 => null,
                    1 => DecodeString(value),
                    _ => throw new InvalidDataException("Invalid theme record type.")
                });
                return;
            }
        }

        private static string DecodeString(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
                return string.Empty;
            return data[0] switch
            {
                0 when (data.Length - 1) % 2 == 0 => Encoding.Unicode.GetString(data[1..]),
                1 => Encoding.Latin1.GetString(data[1..]),
                _ => throw new InvalidDataException("Unsupported Chromium theme string encoding.")
            };
        }

        private readonly record struct BlockHandle(int Offset, int Length);

        private static ReadOnlySpan<byte> ReadBlock(byte[] bytes, BlockHandle block)
        {
            if (block.Offset > bytes.Length - 5 || block.Length > bytes.Length - block.Offset - 5)
                throw new InvalidDataException("Invalid LevelDB block address.");

            int trailer = block.Offset + block.Length;
            VerifyChecksum(bytes.AsSpan(block.Offset, block.Length + 1),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(trailer + 1)));
            var payload = bytes.AsSpan(block.Offset, block.Length);
            return bytes[trailer] switch
            {
                0 => payload,
                1 => DecodeSnappy(payload),
                _ => throw new InvalidDataException("Unsupported LevelDB block compression.")
            };
        }

        private delegate void EntryVisitor(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);

        private static void VisitBlock(ReadOnlySpan<byte> block, EntryVisitor visit)
        {
            if (block.Length < 4)
                throw new InvalidDataException("Invalid LevelDB block.");
            uint restarts = BinaryPrimitives.ReadUInt32LittleEndian(block[^4..]);
            if (restarts > (block.Length - 4) / 4)
                throw new InvalidDataException("Invalid LevelDB restart array.");

            var reader = new Reader(block[..(block.Length - 4 * ((int)restarts + 1))]);
            byte[] key = [];
            while (!reader.Done)
            {
                int shared = ToLength(reader.Varint());
                int added = ToLength(reader.Varint());
                int valueLength = ToLength(reader.Varint());
                if (shared > key.Length)
                    throw new InvalidDataException("Invalid LevelDB key prefix.");
                var suffix = reader.Take(added);
                var next = new byte[shared + suffix.Length];
                key.AsSpan(0, shared).CopyTo(next);
                suffix.CopyTo(next.AsSpan(shared));
                key = next;
                visit(key, reader.Take(valueLength));
            }
        }

        private static byte[] DecodeSnappy(ReadOnlySpan<byte> encoded)
        {
            var reader = new Reader(encoded);
            int expected = ToLength(reader.Varint());
            var decoded = new byte[expected];
            int written = 0;
            while (!reader.Done)
            {
                byte tag = reader.Byte();
                int type = tag & 3;
                int size;
                if (type == 0)
                {
                    int literalTag = tag >> 2;
                    size = literalTag < 60 ? literalTag : ToLength(reader.LittleEndian(literalTag - 59));
                    if (size >= expected - written)
                        throw new InvalidDataException("Invalid Snappy literal.");
                    size++;
                    reader.Take(size).CopyTo(decoded.AsSpan(written));
                    written += size;
                    continue;
                }

                int offset;
                if (type == 1)
                {
                    size = 4 + ((tag >> 2) & 7);
                    offset = ((tag & 0xe0) << 3) + reader.Byte();
                }
                else
                {
                    size = 1 + (tag >> 2);
                    offset = ToLength(reader.LittleEndian(type == 2 ? 2 : 4));
                }
                if (offset <= 0 || offset > written || size > expected - written)
                    throw new InvalidDataException("Invalid Snappy copy.");
                for (int i = 0; i < size; i++, written++)
                    decoded[written] = decoded[written - offset];
            }
            if (written != expected)
                throw new InvalidDataException("Incomplete Snappy block.");
            return decoded;
        }

        private delegate void RecordVisitor(ReadOnlySpan<byte> record);

        private static void VerifyChecksum(ReadOnlySpan<byte> data, uint expected)
        {
            uint crc = uint.MaxValue;
            while (data.Length >= 8)
            {
                crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data[8..];
            }
            foreach (byte value in data)
                crc = BitOperations.Crc32C(crc, value);
            // LevelDB rotates and offsets the stored CRC32C so records can contain their own checksums.
            if (unchecked(BitOperations.RotateRight(~crc, 15) + 0xa282ead8u) != expected)
                throw new InvalidDataException("T3 Code theme storage failed its LevelDB checksum.");
        }

        private static void VisitLog(byte[] data, RecordVisitor visit)
        {
            using var fragments = new MemoryStream();
            bool inFragments = false;
            for (int block = 0; block < data.Length; block += LogBlockSize)
            {
                int end = block + Math.Min(LogBlockSize, data.Length - block);
                int offset = block;
                while (offset <= end - LogHeaderSize)
                {
                    uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 4, 2));
                    byte type = data[offset + 6];
                    offset += LogHeaderSize;
                    if (type == 0 && length == 0)
                        break;
                    // The last physical record can still be in the process of being appended.
                    if (length > end - offset && end == data.Length)
                        return;
                    if (length > end - offset)
                        throw new InvalidDataException("Invalid LevelDB log record.");

                    VerifyChecksum(data.AsSpan(offset - 1, length + 1), checksum);
                    var payload = data.AsSpan(offset, length);
                    offset += length;
                    switch (type)
                    {
                        case 1 when !inFragments:
                            visit(payload);
                            break;
                        case 2 when !inFragments:
                            inFragments = true;
                            fragments.Write(payload);
                            break;
                        case 3 when inFragments:
                            fragments.Write(payload);
                            break;
                        case 4 when inFragments:
                            fragments.Write(payload);
                            visit(fragments.GetBuffer().AsSpan(0, (int)fragments.Length));
                            fragments.SetLength(0);
                            inFragments = false;
                            break;
                        default:
                            throw new InvalidDataException("Unsupported LevelDB log record type.");
                    }
                }
            }
        }

        private static int ToLength(ulong value)
        {
            if (value > (ulong)Array.MaxLength)
                throw new InvalidDataException("LevelDB record is too large.");
            return (int)value;
        }

        private ref struct Reader(ReadOnlySpan<byte> data)
        {
            private ReadOnlySpan<byte> remaining = data;
            public bool Done => remaining.IsEmpty;

            public ReadOnlySpan<byte> Take(int count)
            {
                if (count < 0 || count > remaining.Length)
                    throw new InvalidDataException("Incomplete LevelDB record.");
                var result = remaining[..count];
                remaining = remaining[count..];
                return result;
            }

            public byte Byte() => Take(1)[0];

            public ulong Varint()
            {
                ulong result = 0;
                for (int shift = 0; shift <= 63; shift += 7)
                {
                    byte next = Byte();
                    if (shift == 63 && next > 1)
                        break;
                    result |= (ulong)(next & 127) << shift;
                    if (next < 128)
                        return result;
                }
                throw new InvalidDataException("Invalid variable-length LevelDB number.");
            }

            public ulong LittleEndian(int width)
            {
                ulong result = 0;
                var bytes = Take(width);
                for (int i = 0; i < bytes.Length; i++)
                    result |= (ulong)bytes[i] << (8 * i);
                return result;
            }

            public ReadOnlySpan<byte> SizedBytes() => Take(ToLength(Varint()));
        }
    }
}
