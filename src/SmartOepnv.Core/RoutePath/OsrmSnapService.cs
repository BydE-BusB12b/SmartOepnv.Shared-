using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartOepnv.Core.RoutePath;

public sealed class OsrmSnapService
{
    private const string OsrmHost = "router.project-osrm.org";
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public async Task<OsrmSnapResult> SnapSegmentAsync(
        RoutePathLatLng from,
        RoutePathLatLng to,
        int? travelBearingHint = null,
        CancellationToken ct = default)
        => await SnapPathAsync([from, to], travelBearingHint, ct);

    public async Task<OsrmSnapResult> SnapPathAsync(
        IReadOnlyList<RoutePathLatLng> path,
        int? travelBearingHint = null,
        CancellationToken ct = default)
    {
        _ = travelBearingHint;

        var clean = DedupeConsecutive(path
            .Where(p => double.IsFinite(p.Lat) && double.IsFinite(p.Lon))
            .ToList());
        if (clean.Count < 2)
        {
            return OsrmSnapResult.Failed(clean, "Mindestens zwei gültige Koordinaten nötig.");
        }

        // Zuerst eng an den Wegpunkten und in Fahrtrichtung. unlimited + continue_straight
        // hat die Linie auf die Parallelstraße (z. B. neben der Bahn) gelegt.
        var fit = await TryFittingRouteAsync(clean, radiusMeters: 40, useBearings: true, maxWaypointDistMeters: 55, ct);
        if (fit is not null)
        {
            return fit;
        }

        fit = await TryFittingRouteAsync(clean, radiusMeters: 40, useBearings: false, maxWaypointDistMeters: 55, ct);
        if (fit is not null)
        {
            return fit;
        }

        fit = await TryFittingRouteAsync(clean, radiusMeters: 80, useBearings: false, maxWaypointDistMeters: 90, ct);
        if (fit is not null)
        {
            return fit;
        }

        var anchored = new List<RoutePathLatLng>();
        foreach (var p in clean)
        {
            anchored.Add(await NearestOnRoadOrSameAsync(p, ct));
        }

        if (!PointsEqual(clean, anchored))
        {
            fit = await TryFittingRouteAsync(anchored, radiusMeters: 25, useBearings: true, maxWaypointDistMeters: 45, ct);
            if (fit is not null)
            {
                return fit;
            }

            fit = await TryFittingRouteAsync(anchored, radiusMeters: 25, useBearings: false, maxWaypointDistMeters: 45, ct);
            if (fit is not null)
            {
                return fit;
            }
        }

        return OsrmSnapResult.Failed(clean, "OSRM: keine Straßenroute nahe den Wegpunkten (Linie würde sonst auf eine andere Straße springen).");
    }

    /// <summary>Route nur übernehmen, wenn sie an den Wegpunkten bleibt und kein großer Umweg ist.</summary>
    private async Task<OsrmSnapResult?> TryFittingRouteAsync(
        IReadOnlyList<RoutePathLatLng> waypoints,
        double radiusMeters,
        bool useBearings,
        double maxWaypointDistMeters,
        CancellationToken ct)
    {
        var snap = await TryRouteAsync(waypoints, radiusMeters, useBearings, ct);
        if (snap is null)
        {
            return null;
        }

        // Der Zielpunkt ist das Ende. Eine Sackgasse hinter dem Punkt wird abgeschnitten.
        snap = EndRouteAtDestination(snap, waypoints[^1]);

        if (RoutePathGeo.MaxDistanceWaypointsToRoute(waypoints, snap.Points) > maxWaypointDistMeters)
        {
            return null;
        }

        var chain = RoutePathGeo.PathLengthMeters(waypoints);
        var routed = RoutePathGeo.PathLengthMeters(snap.Points);
        if (chain >= 50 && routed > chain * 1.85 + 160)
        {
            return null;
        }

        return snap;
    }

    private static List<RoutePathLatLng> DedupeConsecutive(List<RoutePathLatLng> path)
    {
        var list = new List<RoutePathLatLng>();
        RoutePathLatLng? last = null;
        foreach (var p in path)
        {
            if (last is not null &&
                Math.Abs(last.Lat - p.Lat) < 1e-9 &&
                Math.Abs(last.Lon - p.Lon) < 1e-9)
            {
                continue;
            }

            list.Add(p);
            last = p;
        }

        return list;
    }

    private static bool PointsEqual(IReadOnlyList<RoutePathLatLng> a, IReadOnlyList<RoutePathLatLng> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (Math.Abs(a[i].Lat - b[i].Lat) > 1e-7 || Math.Abs(a[i].Lon - b[i].Lon) > 1e-7)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<OsrmSnapResult?> TryRouteAsync(
        IReadOnlyList<RoutePathLatLng> waypoints,
        double radiusMeters,
        bool useBearings,
        CancellationToken ct)
    {
        var coord = string.Join(";", waypoints.Select(FormatCoord));
        var radius = Math.Clamp(radiusMeters, 8, 120).ToString("0", CultureInfo.InvariantCulture);
        var radiuses = string.Join(";", Enumerable.Repeat(radius, waypoints.Count));
        var bearings = useBearings
            ? "&bearings=" + Uri.EscapeDataString(BuildBearings(waypoints, rangeDeg: 80))
            : string.Empty;
        var url =
            $"https://{OsrmHost}/route/v1/driving/{coord.Replace(";", "%3B", StringComparison.Ordinal)}" +
            $"?overview=full&geometries=geojson&steps=true&continue_straight=false&alternatives=false" +
            $"&radiuses={Uri.EscapeDataString(radiuses)}{bearings}";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Smart-OEPNV-Planer OSRM-Client");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var parsed = ParseOsrm(body, waypoints);
            return parsed.IsRoadRoute && parsed.Points.Count >= 2 ? parsed : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildBearings(IReadOnlyList<RoutePathLatLng> waypoints, int rangeDeg)
    {
        var parts = new string[waypoints.Count];
        for (var i = 0; i < waypoints.Count; i++)
        {
            // Am Ziel keine Ankunftsrichtung: sonst fährt OSRM am Punkt vorbei
            // in die Sackgasse, wendet am Ende und kommt zurück.
            if (i == waypoints.Count - 1)
            {
                parts[i] = string.Empty;
                continue;
            }

            var origin = waypoints[i];
            var target = waypoints[i + 1];
            if (RoutePathGeo.HaversineMeters(origin, target) < 8)
            {
                parts[i] = string.Empty;
                continue;
            }

            parts[i] = $"{RoutePathGeo.BearingDegrees(origin, target)},{rangeDeg}";
        }

        return string.Join(';', parts);
    }

    private async Task<List<RoutePathLatLng>> FetchNearestCandidatesAsync(
        RoutePathLatLng point,
        CancellationToken ct,
        int number = 5)
    {
        var url =
            $"https://{OsrmHost}/nearest/v1/driving/{FormatCoord(point)}?number={Math.Clamp(number, 1, 10)}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Smart-OEPNV-Planer OSRM-Client");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var root = JsonNode.Parse(body)?.AsObject();
            if (!string.Equals(root?["code"]?.GetValue<string>(), "Ok", StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var list = new List<RoutePathLatLng>();
            if (root?["waypoints"] is not JsonArray waypoints)
            {
                return list;
            }

            foreach (var wp in waypoints.OfType<JsonObject>())
            {
                var loc = wp["location"]?.AsArray();
                if (loc is null || loc.Count < 2)
                {
                    continue;
                }

                var lon = loc[0]?.GetValue<double>() ?? double.NaN;
                var lat = loc[1]?.GetValue<double>() ?? double.NaN;
                if (!double.IsFinite(lat) || !double.IsFinite(lon))
                {
                    continue;
                }

                list.Add(new RoutePathLatLng { Lat = lat, Lon = lon });
            }

            return list;
        }
        catch
        {
            return [];
        }
    }

    private async Task<RoutePathLatLng> NearestOnRoadOrSameAsync(RoutePathLatLng point, CancellationToken ct)
    {
        var candidates = await FetchNearestCandidatesAsync(point, ct, number: 3);
        foreach (var candidate in candidates)
        {
            if (RoutePathGeo.HaversineMeters(point, candidate) <= 40)
            {
                return candidate;
            }
        }

        return point;
    }

    /// <summary>
    /// Schneidet die Linie am Ziel ab, wenn sie danach noch in eine Sackgasse läuft.
    /// </summary>
    private static OsrmSnapResult EndRouteAtDestination(OsrmSnapResult snap, RoutePathLatLng destination)
    {
        var route = snap.Points;
        if (route.Count < 3)
        {
            return snap;
        }

        const double arriveMeters = 40;
        const double pastMeters = 18;
        var dists = new double[route.Count];
        for (var i = 0; i < route.Count; i++)
        {
            dists[i] = RoutePathGeo.HaversineMeters(route[i], destination);
        }

        var approach = -1;
        for (var i = 0; i < route.Count; i++)
        {
            if (dists[i] <= arriveMeters)
            {
                approach = i;
                break;
            }
        }

        if (approach < 0)
        {
            return snap;
        }

        var cut = approach;
        var best = dists[cut];
        for (var i = cut + 1; i < route.Count; i++)
        {
            if (dists[i] + 0.5 < best)
            {
                best = dists[i];
                cut = i;
                continue;
            }

            if (dists[i] <= best + pastMeters)
            {
                continue;
            }

            var tail = 0.0;
            for (var j = cut; j < route.Count - 1; j++)
            {
                tail += RoutePathGeo.HaversineMeters(route[j], route[j + 1]);
            }

            if (tail < 25)
            {
                return snap;
            }

            var trimmed = new List<RoutePathLatLng>(cut + 1);
            for (var j = 0; j <= cut; j++)
            {
                trimmed.Add(route[j]);
            }

            var keepMeters = RoutePathGeo.PathLengthMeters(trimmed) + 5;
            var maneuvers = snap.Maneuvers.Where(m => m.DistanceM <= keepMeters).ToList();
            return snap with { Points = trimmed, Maneuvers = maneuvers };
        }

        return snap;
    }

    private static string FormatCoord(RoutePathLatLng p) =>
        $"{p.Lon.ToString("F7", CultureInfo.InvariantCulture)},{p.Lat.ToString("F7", CultureInfo.InvariantCulture)}";

    private static OsrmSnapResult ParseOsrm(string json, IReadOnlyList<RoutePathLatLng> endpoints)
    {
        if (json.TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            return OsrmSnapResult.Failed(endpoints, "OSRM lieferte HTML statt JSON (Netzwerk/Proxy?).");
        }

        var root = JsonNode.Parse(json)?.AsObject();
        var code = root?["code"]?.GetValue<string>();
        if (!string.Equals(code, "Ok", StringComparison.OrdinalIgnoreCase))
        {
            var msg = root?["message"]?.GetValue<string>() ?? code ?? "Unbekannt";
            return OsrmSnapResult.Failed(endpoints, $"OSRM: {msg}");
        }

        var route = root!["routes"]?.AsArray()?.FirstOrDefault()?.AsObject();
        if (route is null)
        {
            return OsrmSnapResult.Failed(endpoints, "OSRM: keine Route in der Antwort.");
        }

        var points = ParseRouteGeometry(route);
        if (points.Count < 2)
        {
            return OsrmSnapResult.Failed(endpoints, "OSRM: keine Straßengeometrie (Polyline leer).");
        }

        var maneuvers = ParseManeuvers(route);
        return new OsrmSnapResult(points, maneuvers, IsRoadRoute: true, Error: null);
    }

    private static List<RoutePathLatLng> ParseRouteGeometry(JsonObject route)
    {
        var geometry = route["geometry"];
        if (geometry is JsonObject geoObj)
        {
            return ParseCoordinateArray(geoObj["coordinates"]?.AsArray());
        }

        if (geometry is JsonValue geoVal)
        {
            var encoded = geoVal.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(encoded))
            {
                return OsrmPolylineDecoder.Decode(encoded, precision: 5);
            }
        }

        return [];
    }

    private static List<RoutePathLatLng> ParseCoordinateArray(JsonArray? coordinates)
    {
        var points = new List<RoutePathLatLng>();
        if (coordinates is null) return points;
        foreach (var pair in coordinates)
        {
            if (pair is not JsonArray c || c.Count < 2) continue;
            var lon = c[0]?.GetValue<double>() ?? double.NaN;
            var lat = c[1]?.GetValue<double>() ?? double.NaN;
            if (double.IsFinite(lat) && double.IsFinite(lon))
            {
                points.Add(new RoutePathLatLng { Lat = lat, Lon = lon });
            }
        }
        return points;
    }

    private static List<RoutePathSnapManeuver> ParseManeuvers(JsonObject route)
    {
        var maneuvers = new List<RoutePathSnapManeuver>();
        double cumulative = 0;
        string? previousStreet = null;
        var legs = route["legs"]?.AsArray();
        if (legs is null) return maneuvers;

        foreach (var leg in legs.OfType<JsonObject>())
        {
            var steps = leg["steps"]?.AsArray();
            if (steps is null) continue;
            foreach (var step in steps.OfType<JsonObject>())
            {
                var stepStreet = step["name"]?.GetValue<string>()?.Trim();
                var maneuver = step["maneuver"]?.AsObject();
                var type = maneuver?["type"]?.GetValue<string>() ?? string.Empty;
                var modifier = maneuver?["modifier"]?.GetValue<string>() ?? string.Empty;
                var instruction = BuildInstruction(type, modifier, maneuver?["exit"]?.GetValue<int>() ?? -1);
                if (instruction is not null)
                {
                    maneuvers.Add(new RoutePathSnapManeuver
                    {
                        DistanceM = cumulative,
                        Instruction = instruction,
                        CurrentStreet = previousStreet,
                        NextStreet = string.IsNullOrWhiteSpace(stepStreet) ? null : stepStreet,
                        NavSymbolType = MapNavSymbol(type, modifier, maneuver?["exit"]?.GetValue<int>() ?? -1)
                    });
                }
                cumulative += Math.Max(0, step["distance"]?.GetValue<double>() ?? 0);
                if (!string.IsNullOrWhiteSpace(stepStreet)) previousStreet = stepStreet;
            }
        }

        return maneuvers;
    }

    private static string? BuildInstruction(string type, string modifier, int exit)
    {
        var t = type.ToLowerInvariant();
        var m = modifier.ToLowerInvariant();
        return t switch
        {
            "depart" => "Start",
            "arrive" => "Ziel",
            "roundabout" when exit > 0 => $"{exit}. Ausfahrt Kreisverkehr",
            "roundabout" => "Kreisverkehr",
            "turn" or "new name" or "merge" or "on ramp" or "off ramp" or "fork" or "end of road" => m switch
            {
                "left" => "Links abbiegen",
                "right" => "Rechts abbiegen",
                "slight left" => "Leicht links",
                "slight right" => "Leicht rechts",
                "sharp left" => "Scharf links",
                "sharp right" => "Scharf rechts",
                "uturn" => "Wenden",
                _ => "Geradeaus"
            },
            _ => null
        };
    }

    private static string MapNavSymbol(string type, string modifier, int exit = -1)
    {
        var m = modifier.ToLowerInvariant();
        if (type.Equals("roundabout", StringComparison.OrdinalIgnoreCase))
        {
            var isFiveArm = m.Contains('5');
            var suffix = isFiveArm ? "_5" : "_4";
            var exitNum = exit > 0 ? Math.Min(exit, isFiveArm ? 5 : 4) : 2;
            return $"roundabout_{exitNum}{suffix}";
        }
        return m switch
        {
            "left" => "left",
            "right" => "right",
            "slight left" => "slight_left",
            "slight right" => "slight_right",
            "uturn" => "u_turn_custom",
            "straight" => "straight",
            _ => "straight"
        };
    }
}

public sealed record OsrmSnapResult(
    IReadOnlyList<RoutePathLatLng> Points,
    IReadOnlyList<RoutePathSnapManeuver> Maneuvers,
    bool IsRoadRoute,
    string? Error)
{
    public static OsrmSnapResult Failed(IReadOnlyList<RoutePathLatLng> endpoints, string error) =>
        new(endpoints, [], false, error);
}

internal static class OsrmPolylineDecoder
{
    public static List<RoutePathLatLng> Decode(string encoded, int precision)
    {
        if (string.IsNullOrEmpty(encoded)) return [];
        var factor = Math.Pow(10, precision);
        var index = 0;
        var lat = 0;
        var lng = 0;
        var outList = new List<RoutePathLatLng>();
        while (index < encoded.Length)
        {
            var result = 0;
            var shift = 0;
            int b;
            do
            {
                b = encoded[index++] - 63;
                result |= (b & 0x1f) << shift;
                shift += 5;
            } while (b >= 0x20 && index < encoded.Length);

            var dLat = (result & 1) != 0 ? ~(result >> 1) : result >> 1;
            lat += dLat;

            result = 0;
            shift = 0;
            do
            {
                b = encoded[index++] - 63;
                result |= (b & 0x1f) << shift;
                shift += 5;
            } while (b >= 0x20 && index < encoded.Length);

            var dLng = (result & 1) != 0 ? ~(result >> 1) : result >> 1;
            lng += dLng;

            outList.Add(new RoutePathLatLng
            {
                Lat = lat / factor,
                Lon = lng / factor
            });
        }
        return outList;
    }
}
