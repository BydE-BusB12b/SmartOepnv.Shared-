using System.Text.Json;

namespace SmartOepnv.Core.RoutePath;

public static class RecordedLinePath
{
    public static RoutePathDraft Prepare(RoutePathDraft source, JsonElement points)
    {
        if (points.GetArrayLength() is < 2 or > 100000)
            throw new InvalidDataException("Ungültige Anzahl GPS-Punkte.");
        var draft = RoutePathDraftCloner.Clone(source);
        RoutePathDraftMutator.ClearSegmentsAndSnap(draft);
        draft.Nodes.RemoveAll(n => n.Type is RoutePathNodeType.MANUAL_WAYPOINT or RoutePathNodeType.AUTO_WAYPOINT);
        var track = new List<RoutePathLatLng>();
        var distances = new List<double>();
        double length = 0;
        foreach (var p in points.EnumerateArray())
        {
            var point = new RoutePathLatLng { Lat = p[0].GetDouble(), Lon = p[1].GetDouble() };
            if (Math.Abs(point.Lat) > 90 || Math.Abs(point.Lon) > 180)
                throw new InvalidDataException("GPS-Koordinaten außerhalb des gültigen Bereichs.");
            if (track.Count > 0) length += RoutePathGeo.HaversineMeters(track[^1], point);
            distances.Add(length);
            track.Add(point);
        }
        if (length < 10) throw new InvalidDataException("Die Aufnahme ist kürzer als 10 Meter.");

        // Haltestellen nur in Fahrtreihenfolge und in unmittelbarer Nähe einbinden.
        var anchors = new SortedDictionary<int, RoutePathNode>();
        int start = 0;
        foreach (var stop in draft.Nodes.Where(n => n.Type == RoutePathNodeType.STOP))
        {
            var location = new RoutePathLatLng { Lat = stop.Lat, Lon = stop.Lon };
            int best = -1;
            double nearest = 45;
            for (int i = start; i < track.Count; i++)
            {
                double d = RoutePathGeo.HaversineMeters(location, track[i]);
                if (d < nearest) { best = i; nearest = d; }
                if (best >= 0 && distances[i] - distances[best] > 100) break;
            }
            if (best < 0) continue;
            anchors.Add(best, stop);
            start = best + 1;
        }

        int last = 0;
        for (int i = 0; i < track.Count; i++)
        {
            if (!anchors.ContainsKey(i))
            {
                if (i != 0 && i != track.Count - 1 && distances[i] - distances[last] < 250) continue;
                var node = new RoutePathNode {
                    Id = "gps_" + Guid.NewGuid().ToString("N"),
                    Type = RoutePathNodeType.MANUAL_WAYPOINT,
                    Title = $"GPS · {distances[i] / 1000:0.00} km",
                    Lat = track[i].Lat, Lon = track[i].Lon
                };
                draft.Nodes.Add(node);
                anchors.Add(i, node);
            }
            if (i > 0)
            {
                var from = anchors[last].Id;
                var to = anchors[i].Id;
                var key = RoutePathDraft.SegmentEdgeKey(from, to);
                draft.Segments.Add(new RoutePathSegment {
                    Order = draft.Segments.Count + 1, FromNodeId = from, ToNodeId = to
                });
                draft.RoadSnappedEdgeKeys.Add(key);
                draft.RoadSegmentPolylines[key] = track.GetRange(last, i - last + 1);
            }
            last = i;
        }
        RoutePathSnapOrchestrator.RebuildMergedShapeAndManeuvers(draft);
        return draft;
    }
}
