using System.Text.Json.Nodes;

namespace SmartOepnv.Core.RoutePackage;

public sealed class TrunkRoutes
{
    private const string Field = "routeTrunkDirections";
    private readonly Dictionary<string, string> _directions = new(StringComparer.Ordinal);

    public static string Line(string key)
    {
        var line = RouteDisplayHelper.Parse(key).LineCourse?.Split('/')[0].Trim() ?? "";
        return int.TryParse(line, out var number) ? number.ToString() : line.ToUpperInvariant();
    }

    public string? Get(string key) =>
        _directions.GetValueOrDefault(RouteDisplayHelper.ToDistributionDisplayString(key));

    public string? Assigned(string key, string direction)
    {
        var line = Line(key);
        return _directions.FirstOrDefault(pair => pair.Value == direction && Line(pair.Key) == line).Key;
    }

    public bool Set(string key, string? direction)
    {
        var normalized = RouteDisplayHelper.ToDistributionDisplayString(key);
        if (direction is null) return _directions.Remove(normalized);
        if (direction is not ("hin" or "rueck") || Line(normalized).Length == 0) return false;
        var owner = Assigned(normalized, direction);
        if (owner != null && owner != normalized) return false;
        _directions[normalized] = direction;
        return true;
    }

    public void Move(string oldKey, string newKey)
    {
        var old = RouteDisplayHelper.ToDistributionDisplayString(oldKey);
        if (old == RouteDisplayHelper.ToDistributionDisplayString(newKey)) return;
        if (_directions.Remove(old, out var direction) && Get(newKey) == null)
            Set(newKey, direction);
    }

    public void Load(JsonObject root)
    {
        _directions.Clear();
        if (root[Field] is not JsonObject entries) return;
        foreach (var (key, node) in entries)
            if (node is JsonValue value && value.TryGetValue<string>(out var direction))
                Set(key, direction);
    }

    public void Save(JsonObject root, IEnumerable<string> routes)
    {
        var entries = new JsonObject();
        foreach (var key in routes.Select(RouteDisplayHelper.ToDistributionDisplayString).Distinct())
            if (_directions.TryGetValue(key, out var direction)) entries[key] = direction;
        // Auch eine leere Zuordnung muss alte Markierungen auf dem Gerät entfernen.
        root[Field] = entries;
    }
}