using System.Text.Json.Nodes;

namespace SmartOepnv.Core.RoutePackage;

/// <summary>Ferienbindung pro Route in <c>routeSchoolHolidayMode</c>.</summary>
public static class RouteSchoolHolidayEditor
{
    public const string RootFieldName = "routeSchoolHolidayMode";

    public static Dictionary<string, RouteSchoolHolidayMode> LoadFromRoot(JsonObject root)
    {
        var result = new Dictionary<string, RouteSchoolHolidayMode>(StringComparer.Ordinal);
        if (root[RootFieldName] is not JsonObject map)
        {
            return result;
        }

        foreach (var entry in map)
        {
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            var mode = RouteSchoolHolidayModeText.ParseId(entry.Value?.GetValue<string>());
            if (mode != RouteSchoolHolidayMode.Always)
            {
                result[entry.Key.Trim()] = mode;
            }
        }

        return result;
    }

    public static RouteSchoolHolidayMode GetMode(
        IDictionary<string, RouteSchoolHolidayMode> map,
        string routeDisplayKey)
    {
        var trimmed = (routeDisplayKey ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return RouteSchoolHolidayMode.Always;
        }

        if (map.TryGetValue(trimmed, out var mode))
        {
            return mode;
        }

        foreach (var key in map.Keys)
        {
            if (RouteDisplayHelper.RouteKeysMatchSameSchedule(key, trimmed))
            {
                return map[key];
            }
        }

        var fromLabel = RouteSchoolHolidayModeText.ParseLabel(RouteDisplayHelper.GetSchoolHolidayLabel(trimmed));
        if (fromLabel != RouteSchoolHolidayMode.Always)
        {
            return fromLabel;
        }

        // Kanonischer Schlüssel ohne Ferienkennung: nur übernehmen, wenn genau eine Variante existiert.
        var matches = map
            .Where(pair => RouteDisplayHelper.RouteKeysMatch(pair.Key, trimmed))
            .Select(pair => pair.Value)
            .Distinct()
            .ToList();
        return matches.Count == 1 ? matches[0] : RouteSchoolHolidayMode.Always;
    }

    public static void SetMode(
        IDictionary<string, RouteSchoolHolidayMode> map,
        string routeDisplayKey,
        RouteSchoolHolidayMode mode)
    {
        var trimmed = (routeDisplayKey ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        RemoveRoute(map, trimmed);
        if (mode != RouteSchoolHolidayMode.Always)
        {
            map[trimmed] = mode;
        }
    }

    public static void RemoveRoute(IDictionary<string, RouteSchoolHolidayMode> map, string routeDisplayKey)
    {
        var trimmed = (routeDisplayKey ?? string.Empty).Trim();
        map.Remove(trimmed);
        foreach (var key in map.Keys
                     .Where(key => RouteDisplayHelper.RouteKeysMatchSameSchedule(key, trimmed))
                     .ToList())
        {
            map.Remove(key);
        }
    }

    public static void RenameRouteKey(
        IDictionary<string, RouteSchoolHolidayMode> map,
        string oldRouteKey,
        string newRouteKey)
    {
        var oldTrimmed = (oldRouteKey ?? string.Empty).Trim();
        var newTrimmed = (newRouteKey ?? string.Empty).Trim();
        if (oldTrimmed.Length == 0 || newTrimmed.Length == 0 ||
            string.Equals(oldTrimmed, newTrimmed, StringComparison.Ordinal))
        {
            return;
        }

        var mode = GetMode(map, oldTrimmed);
        RemoveRoute(map, oldTrimmed);
        if (mode != RouteSchoolHolidayMode.Always)
        {
            map[newTrimmed] = mode;
        }
    }

    public static void SaveToRoot(
        JsonObject root,
        IEnumerable<string> routeKeys,
        IDictionary<string, RouteSchoolHolidayMode> map)
    {
        var obj = new JsonObject();
        foreach (var routeKey in routeKeys
                     .Where(key => !string.IsNullOrWhiteSpace(key))
                     .Select(key => key.Trim())
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(key => key, StringComparer.OrdinalIgnoreCase))
        {
            var mode = GetMode(map, routeKey);
            var id = RouteSchoolHolidayModeText.ToId(mode);
            // „always“ mitschreiben, damit ein Lite-Update eine frühere Ferienbindung wieder aufhebt.
            obj[routeKey] = id.Length == 0 ? "always" : id;
        }

        if (obj.Count == 0)
        {
            root.Remove(RootFieldName);
        }
        else
        {
            root[RootFieldName] = obj;
        }
    }
}
