using System.Reflection;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.BodyKit;

/// <summary>One weapon entry inside a <see cref="GameProfile"/> JSON document.</summary>
public sealed class ProfileGun
{
    public ItemSheet Item { get; set; } = new();
    public string Label { get; set; } = "";
}

/// <summary>Unified loader for per-game <c>profile.json</c> files.</summary>
public sealed class GameProfile
{
    public string Game { get; set; } = "";
    public LookSpec Look { get; set; } = new();
    public MoveSpec Move { get; set; } = new();
    public List<ProfileGun> Guns { get; set; } = [];

    public FootMotorConfig ToFootMotorConfig() => FootMotorConfig.FromSpecs(Move, Look);

    public static GameProfile Load(string path) => Load(File.ReadAllBytes(path));

    public static GameProfile Load(ReadOnlySpan<byte> utf8Json) => Json.Decode<GameProfile>(utf8Json);
}

/// <summary>Resolves and deserializes <c>GridMap</c> (<c>.bbmap</c>) packages, and tracks, from disk or streams.</summary>
public static class MapPackageResolver
{
    public static GridMap? LoadFromDirectory(string directory, string searchPattern, Func<GridMap, bool>? filter = null)
    {
        if (!Directory.Exists(directory))
            return null;
        string? latest = Directory.GetFiles(directory, searchPattern)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (latest is null)
            return null;
        GridMap map = LoadFromFile(latest);
        return filter is null || filter(map) ? map : null;
    }

    public static List<GridMap> LoadAllFromDirectory(string directory, string searchPattern, Func<GridMap, bool>? filter = null)
    {
        List<GridMap> maps = [];
        if (!Directory.Exists(directory))
            return maps;
        foreach (string path in Directory.GetFiles(directory, searchPattern).Order())
        {
            GridMap map = LoadFromFile(path);
            if (filter is null || filter(map))
                maps.Add(map);
        }
        return maps;
    }

    /// <summary>The newest package of a track (<c>id-hash.bbtrack</c>) in a folder; null when there is none.</summary>
    public static TrackPackage? LoadTrack(string directory, string id)
    {
        if (!Directory.Exists(directory))
            return null;
        // Another track's id may begin with this one's and a dash: a hash is 64 characters, and nothing else is.
        string? latest = Directory.GetFiles(directory, id + "-*" + TrackPackage.Extension)
            .Where(f => Path.GetFileNameWithoutExtension(f).Length == id.Length + 1 + 64)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        return latest is null ? null : TrackPackage.Deserialize(File.ReadAllBytes(latest));
    }

    public static GridMap LoadFromFile(string path) => GridMap.Deserialize(File.ReadAllBytes(path));

    public static GridMap LoadFromStream(Stream stream)
    {
        using MemoryStream ms = new();
        stream.CopyTo(ms);
        return GridMap.Deserialize(ms.ToArray());
    }

    public static GridMap? LoadFromEmbeddedResource(Assembly assembly, string resourceName)
    {
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        return stream is null ? null : LoadFromStream(stream);
    }
}
