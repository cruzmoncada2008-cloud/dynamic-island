using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DynamicIsland;

/// Lyrics from LRCLIB (lrclib.net): free, no account, no API key. Only the song title/artist are sent.
static class Lyrics
{
    static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        DefaultRequestHeaders = { { "User-Agent", "DynamicIsland/1.0" } },
    };

    static readonly Regex Stamp = new(@"\[(\d+):(\d+(?:[.:]\d+)?)\]");

    /// Synced lines when available, otherwise plain lines (all at 0:00). Empty list = nothing found / offline.
    public static async Task<(List<(TimeSpan At, string Text)> Lines, bool Synced)> FetchAsync(string title, string artist)
    {
        var url = string.IsNullOrWhiteSpace(artist)
            ? $"https://lrclib.net/api/search?q={Uri.EscapeDataString(title)}"
            : $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            var hits = doc.RootElement.EnumerateArray().ToList();
            if (hits.Select(h => Str(h, "syncedLyrics")).FirstOrDefault(s => s != null) is { } lrc)
                return (ParseLrc(lrc), true);
            if (hits.Select(h => Str(h, "plainLyrics")).FirstOrDefault(s => s != null) is { } plain)
                return (plain.Split('\n').Select(l => (TimeSpan.Zero, l.Trim())).ToList(), false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { }
        return (new(), false);
    }

    static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    /// "[01:02.50] text" → (1:02.5, "text"). Lines with several stamps repeat; metadata tags ([ar:..]) are skipped.
    public static List<(TimeSpan At, string Text)> ParseLrc(string lrc)
    {
        var list = new List<(TimeSpan At, string Text)>();
        foreach (var raw in lrc.Split('\n'))
        {
            var stamps = Stamp.Matches(raw);
            if (stamps.Count == 0) continue;
            var text = raw[(stamps[^1].Index + stamps[^1].Length)..].Trim();
            foreach (Match m in stamps)
                list.Add((TimeSpan.FromMinutes(int.Parse(m.Groups[1].Value))
                        + TimeSpan.FromSeconds(double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture)), text));
        }
        list.Sort((a, b) => a.At.CompareTo(b.At));
        return list;
    }

    /// Index of the line being sung at pos (-1 before the first line).
    public static int LineAt(List<(TimeSpan At, string Text)> lines, TimeSpan pos)
    {
        int i = -1;
        while (i + 1 < lines.Count && lines[i + 1].At <= pos) i++;
        return i;
    }
}
