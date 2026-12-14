using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PlaylistDownloader.Engine;

public sealed record Hit(string VideoId, string Title, List<string> Artists, int Seconds);

/// <summary>Song search on YouTube Music (the request the ytmusicapi library makes).</summary>
public static class YtMusic
{
    private const string SongsOnly = "EgWKAQIIAWoMEA4QChADEAQQCRAF";
    private static readonly HttpClient Http = Common.NewClient(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:88.0) Gecko/20100101 Firefox/88.0");

    public static async Task<List<Hit>> Search(string query, CancellationToken stop)
    {
        var body = new JsonObject
        {
            ["context"] = new JsonObject
            {
                ["client"] = new JsonObject
                {
                    ["clientName"] = "WEB_REMIX",
                    ["clientVersion"] = $"1.{DateTime.UtcNow:yyyyMMdd}.01.00",
                    ["hl"] = "en",
                },
                ["user"] = new JsonObject(),
            },
            ["query"] = query,
            ["params"] = SongsOnly,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://music.youtube.com/youtubei/v1/search?alt=json&prettyPrint=false")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Origin", "https://music.youtube.com");
        request.Headers.TryAddWithoutValidation("Cookie", "SOCS=CAI");
        using var response = await Http.SendAsync(request, stop);
        response.EnsureSuccessStatusCode();
        return Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync(stop)), 5);
    }

    public static List<Hit> Parse(JsonNode? root, int limit)
    {
        var rows = new List<JsonObject>();
        Collect(root, rows);
        var hits = new List<Hit>();
        foreach (var row in rows)
        {
            var id = row["playlistItemData"]?["videoId"]?.GetValue<string>();
            if (id == null) continue;
            var columns = (row["flexColumns"] as JsonArray)?.Select(c =>
                (c?["musicResponsiveListItemFlexColumnRenderer"]?["text"]?["runs"] as JsonArray)?.OfType<JsonObject>().ToList() ?? []).ToList() ?? [];
            if (columns.Count < 2 || columns[0].Count == 0) continue;
            var title = columns[0][0]["text"]?.GetValue<string>() ?? "";
            var artists = new List<string>();
            var seconds = 0;
            var part = 0;  // the second line reads "artist & artist • album • 3:45"
            foreach (var run in columns[1])
            {
                var text = run["text"]?.GetValue<string>() ?? "";
                if (text == " • ") { part++; continue; }
                var time = Regex.Match(text, @"^(?:(\d+):)?(\d{1,2}):(\d\d)$");
                if (time.Success)
                    seconds = (time.Groups[1].Success ? int.Parse(time.Groups[1].Value) * 3600 : 0)
                        + int.Parse(time.Groups[2].Value) * 60 + int.Parse(time.Groups[3].Value);
                else if (part == 0 && text.Trim() is not ("&" or ",") && text != "Song")
                    artists.Add(text);
                else if (part == 0 && text == "Song") part--;
            }
            hits.Add(new Hit(id, title, artists, seconds));
            if (hits.Count == limit) break;
        }
        return hits;
    }

    private static void Collect(JsonNode? node, List<JsonObject> rows)
    {
        if (node is JsonObject o)
            foreach (var (key, value) in o)
            {
                if (key == "musicResponsiveListItemRenderer" && value is JsonObject row) rows.Add(row);
                else Collect(value, rows);
            }
        else if (node is JsonArray a)
            foreach (var value in a) Collect(value, rows);
    }

    /// <summary>Ratcliff/Obershelp similarity, the measure Python's SequenceMatcher uses.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length + b.Length == 0) return 1;
        return 2.0 * Matches(a, 0, a.Length, b, 0, b.Length) / (a.Length + b.Length);
    }

    private static int Matches(string a, int a0, int a1, string b, int b0, int b1)
    {
        int bestA = a0, bestB = b0, size = 0;
        var previous = new int[b1 - b0 + 1];
        for (var i = a0; i < a1; i++)
        {
            var current = new int[b1 - b0 + 1];
            for (var j = b0; j < b1; j++)
            {
                if (a[i] != b[j]) continue;
                var n = current[j - b0 + 1] = previous[j - b0] + 1;
                if (n > size) (bestA, bestB, size) = (i - n + 1, j - n + 1, n);
            }
            previous = current;
        }
        if (size == 0) return 0;
        return size + Matches(a, a0, bestA, b, b0, bestB) + Matches(a, bestA + size, a1, b, bestB + size, b1);
    }
}
