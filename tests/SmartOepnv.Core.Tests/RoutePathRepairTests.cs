using SmartOepnv.Core.RoutePath;
using Xunit;

namespace SmartOepnv.Core.Tests;

public sealed class RoutePathRepairTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairReordersReconnectedMiddleAndPreservesExistingSnaps(bool reverseMiddleEdge)
    {
        var draft = new RoutePathDraft
        {
            Nodes =
            [
                new() { Id = "stop_0", Lat = 51, Lon = 7 },
                new() { Id = "a", Type = RoutePathNodeType.MANUAL_WAYPOINT, Lat = 51, Lon = 7.06 },
                new() { Id = "b", Type = RoutePathNodeType.MANUAL_WAYPOINT, Lat = 51, Lon = 7.07 },
                new() { Id = "c", Type = RoutePathNodeType.MANUAL_WAYPOINT, Lat = 51, Lon = 7.08 },
                new() { Id = "stop_1", Lat = 51, Lon = 7.14 }
            ],
            Segments =
            [
                new() { Order = 1, FromNodeId = "stop_0", ToNodeId = "a" },
                new() { Order = 2, FromNodeId = "c", ToNodeId = "stop_1" },
                new() { Order = 3, FromNodeId = "b", ToNodeId = "c" },
                new() { Order = 4, FromNodeId = "a", ToNodeId = "b" }
            ]
        };
        var edgeKey = RoutePathDraft.SegmentEdgeKey("c", "stop_1");
        var reversedKey = RoutePathDraft.SegmentEdgeKey("c", "b");
        if (reverseMiddleEdge)
        {
            var middle = draft.Segments[2];
            (middle.FromNodeId, middle.ToNodeId) = (middle.ToNodeId, middle.FromNodeId);
            draft.RoadSnappedEdgeKeys.Add(reversedKey);
            draft.RoadSegmentManeuvers[reversedKey] = [new() { DistanceM = 10, Instruction = "Links abbiegen" }];
        }

        draft.RoadSnappedEdgeKeys.Add(edgeKey);
        draft.RoadSegmentPolylines[edgeKey] =
        [
            new() { Lat = 51, Lon = 7.08 },
            new() { Lat = 51, Lon = 7.11 },
            new() { Lat = 51, Lon = 7.14 }
        ];
        draft.RoadSegmentManeuvers[edgeKey] = [new() { DistanceM = 100, Instruction = "Rechts abbiegen" }];
        RoutePathSnapOrchestrator.RebuildMergedShapeAndManeuvers(draft);
        Assert.Equal(7.07, draft.SnappedShape[^1].Lon);

        Assert.True(RoutePathDraftRepair.TryRepair(draft, out var reversedConnections));

        Assert.Equal(reverseMiddleEdge ? 1 : 0, reversedConnections);
        Assert.DoesNotContain(reversedKey, draft.RoadSnappedEdgeKeys);
        Assert.Equal(new[] { "a", "b", "c", "stop_1" }, draft.Segments.Select(s => s.ToNodeId));
        Assert.Equal(5, draft.Nodes.Count);
        Assert.Contains(edgeKey, draft.RoadSnappedEdgeKeys);
        Assert.Equal(3, draft.RoadSegmentPolylines[edgeKey].Count);
        Assert.Equal("Rechts abbiegen", Assert.Single(draft.SnappedManeuvers).Instruction);
        Assert.Equal(7.14, draft.SnappedShape[^1].Lon);
    }
}
