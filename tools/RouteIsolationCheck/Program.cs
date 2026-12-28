using SmartOepnv.Core.RoutePackage;
using System.Text.Json.Nodes;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var a = "Test (Linie: 047/01, Fahrt: 9508)";
var b = "Test (Linie: 047/01, Fahrt: 9508, Verkehr: Montag-Freitag)";
var c = "Test (Linie: 047/01, Fahrt: 9508, Verkehr: Samstag)";
JsonArray Trip(string time) => JsonNode.Parse($$"""
[{"plannerStopCode":"00001","time":"{{time}}"},{"plannerStopCode":"00002","time":"09:00"},
 {"plannerStopCode":"00001","time":"09:30","isEndStop":true}]
""")!.AsArray();
foreach (var reverse in new[] { false, true })
{
    var stops = new JsonObject();
    foreach (var key in reverse ? new[] {c,b,a} : new[] {a,b,c})
        stops[key] = Trip(key == a ? "06:00" : key == b ? "07:00" : "08:00");
    var root = new JsonObject { ["routeStops"] = stops, ["routes"] = new JsonArray(b,c) };
    var test = EditableRoutePackage.FromJson(root.ToJsonString());
    Check(test.GetStops(b).Count == 3 && test.GetStops(c).Count == 3, "Separate variants");
    Check(test.GetStops(b)[0].Time == "07:00" && test.GetStops(c)[0].Time == "08:00", "Variant times");
}
foreach (var identical in new[] { true, false })
{
    var stops = Trip("07:00");
    foreach (var point in Trip(identical ? "07:00" : "08:00"))
        stops.Add(point!.DeepClone());
    var root = new JsonObject { ["routeStops"] = new JsonObject { [a] = stops }, ["routes"] = new JsonArray(a) };
    var test = EditableRoutePackage.FromJson(root.ToJsonString());
    Check(test.GetStops(a).Count == (identical ? 3 : 6), "Repeated stops vs. duplicated trip");
}
Console.WriteLine("Variant order, return stops and repeated blocks OK");
if (args.Length == 0) return;
// Work on a snapshot in memory only. Never write customer routes.
var package = EditableRoutePackage.FromJson(File.ReadAllText(args[0]));
var baseline = package.RouteNames.ToDictionary(k => k,
    k => package.GetStops(k).Select(s => (s.PlannerStopCode, s.Time)).ToArray());
for (var pass = 0; pass <= 2; pass++)
{
    var routes = package.RouteNames.ToArray();
    var doubles = routes.Where(k => {
        var list = package.GetStops(k);
        var half = list.Count / 2;
        return half >= 2 && list.Count % 2 == 0 && list.Take(half).Select(x => (x.PlannerStopCode,x.Time))
            .SequenceEqual(list.Skip(half).Select(x => (x.PlannerStopCode,x.Time)));
    }).ToArray();
    var sample = routes.Where(k => k.Contains("9508")).Select(k => package.GetStops(k).Count);
    Console.WriteLine($"pass={pass} routes={routes.Length} duplicates={doubles.Length} 9508={string.Join(",",sample)}");
    var changed = routes.Count(k => !baseline.TryGetValue(k, out var expected) ||
        !expected.SequenceEqual(package.GetStops(k).Select(s => (s.PlannerStopCode, s.Time))));
    Console.WriteLine($"Changed stop sequences: {changed}");
    Check(changed == 0 && routes.Length == baseline.Count && doubles.Length == 0, "Round trip");
    if (pass < 2) package = EditableRoutePackage.FromJson(package.ToJson(false,false,false));
}
