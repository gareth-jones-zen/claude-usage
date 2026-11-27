using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUsage;

/// <summary>What npm's registry says is the latest ccusage binary.</summary>
public sealed record UpstreamRelease(string Version, string Tarball, string Integrity);

/// <summary>Is there a newer ccusage than the one shipped? Asked of npm's registry (one GET; no Node), for the tool's
/// maintainer: a newer one is an item on the review queue, raised once per version, and nothing is downloaded.</summary>
public static class Upstream
{
    public const string ItemType = "ccusage-update";

    public static string Url(UpstreamSettings settings) => $"{settings.Registry}/{settings.Package}/latest";

    public static string Get(string url)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("claude-usage");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client.GetStringAsync(url).GetAwaiter().GetResult();
    }

    public static UpstreamRelease Parse(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"the registry's answer isn't JSON: {error.Message}");
        }
        string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        var dist = root?["dist"] as JsonObject;
        if (Text(root?["version"]) is not { } version || Text(dist?["tarball"]) is not { } tarball || Text(dist?["integrity"]) is not { } integrity)
            throw new InvalidDataException("the registry's answer has no version, dist.tarball or dist.integrity.");
        if (!System.Version.TryParse(version, out _))
            throw new InvalidDataException($"the registry's version '{version}' isn't a plain x.y.z version.");
        return new UpstreamRelease(version, tarball, integrity);
    }

    /// <summary>True when <paramref name="latest"/> is a higher version than <paramref name="bundled"/> (both x.y.z;
    /// a pre-release or anything else unreadable is never "newer").</summary>
    public static bool IsNewer(string latest, string bundled) =>
        System.Version.TryParse(latest, out var l) && System.Version.TryParse(bundled, out var b) && l > b;

    /// <summary>The review item for a newer ccusage: everything ccusage.pin.toml needs.</summary>
    public static JsonObject Item(string bundled, UpstreamRelease latest, string package) => new()
    {
        ["title"] = $"ccusage {latest.Version} is out (claude-usage ships {bundled})",
        ["package"] = package,
        ["bundled"] = bundled,
        ["latest"] = latest.Version,
        ["tarball"] = latest.Tarball,
        ["integrity"] = latest.Integrity,
    };
}
