using SmartOepnv.Core.Dienstvorlagen;
using SmartOepnv.Core.RoutePackage;
using Xunit;

namespace SmartOepnv.Core.Tests;

public class ErsatzfahrplanImportTests
{
    [Fact]
    public void Vehicle_sheet_preserves_course_split_rows_and_early_first_trip()
    {
        var result = DutyTemplateErsatzfahrplanParser.ParseTextLines(
            [
                "RE 4 Gültig: 29.12.2026",
                "Rheydt Hbf → Aachen Hbf",
                "6152 6153",
                "Bahnhof Ersatzhaltestelle / Halteposition Bussteig",
                "5 5",
                "Rheydt Hbf (H) Rheydt Hbf ab 19:15 00:15",
                "6 Erkelenz (H) Erkelenz Bf. | ab",
                "19:37 00:37",
                "Aachen Hbf (H) Aachen Hbf an 21:19 02:19",
                "Wagen 5: 004/01",
                "Aachen Hbf → Rheydt Hbf",
                "6151",
                "Bahnhof Ersatzhaltestelle / Halteposition Bussteig 5",
                "Aachen Hbf (H) Aachen Hbf ab 02:53",
                "Rheydt Hbf (H) Rheydt Hbf an 04:57",
                "Wagen 5: 004/01"
            ], "wagen.pdf");
        Assert.Equal("004/01", result.Hints.LineCourse);
        Assert.Equal("29.12.2026", result.Hints.Validity);
        Assert.Equal(new[] { "6151", "6152", "6153" }, result.Rows.Select(row => row.TripNumber));
        Assert.Equal("00:37", result.Rows[2].TimingPoints[1].Time);
    }

    [Fact]
    public void Bus_columns_are_numbered_by_departure_and_keep_replacement_platforms()
    {
        var result = DutyTemplateErsatzfahrplanParser.ParseTextLines(
            [
                "S 28 gültig am 25.11.2026",
                "Neuss → Kaarst",
                "Bahnhof Ersatzhaltestelle BUS BUS",
                "Neuss Hbf (H) Neuss Hbf, Bussteig 8 ab 07:03 09:23",
                "Kaarster See (H) Kaarster See, Bussteig 2 an 07:27 09:47",
                "Kaarst → Neuss",
                "Bahnhof Ersatzhaltestelle BUS BUS",
                "Kaarster See (H) Kaarster See, Bussteig 1 ab 07:27 09:47",
                "(H) Neuss Hbf, Bussteig 1",
                "Neuss Hbf an 07:51 10:11",
                "Bahnhof Nordseite"
            ], "ersatzfahrplan.png");

        Assert.Equal("S28", result.Hints.Line);
        Assert.Equal("25.11.2026", result.Hints.Validity);
        Assert.Equal(["1", "2", "3", "4"], result.Rows.Select(row => row.TripNumber));
        Assert.Equal("Kaarster See, Bussteig 2", result.Rows[0].ToStop);
        Assert.Equal("Kaarster See, Bussteig 1", result.Rows[1].FromStop);
        Assert.Equal("Neuss Hbf, Bussteig 1 / Bahnhof Nordseite", result.Rows[1].ToStop);
        Assert.Equal("Folgefahrt 2 um 07:27", result.Rows[0].Remark);
        Assert.Equal("Folgefahrt 3 um 09:23", result.Rows[1].Remark);
        Assert.Empty(result.Rows[3].Remark);
    }

    [Fact]
    public void Route_import_saves_only_matching_connections_and_applies_service_date()
    {
        const string template = "Vorlage";
        var package = EditableRoutePackage.FromJson("""{"routes":["Vorlage"]}""");
        package.ReplaceStopsForRoute(template, [new RouteStopItem { Name = "A" }, new RouteStopItem { Name = "B" }]);
        var date = new DateOnly(2026, 11, 25);
        var request = new UmlaufImportPlanner.Request(template, null, null, "S28", [DutyOperatingDay.Wednesday],
            [
                Trip("1", "A", "B", "23:40", "00:05"),
                Trip("2", "X", "Y", "23:45", "00:08"),
                Trip("3", "B", "A", "00:10", "00:30"),
                Trip("4", "B", "A", "00:15", "00:35")
            ], AddAusfahrt: false, IsReplacementSchedule: true, ServiceDate: date);

        var result = UmlaufImportPlanner.Import(package, request);

        Assert.Equal(4, result.CreatedCount);
        Assert.Equal(1, result.LinkedRouteChangeCount);
        for (var index = 0; index < result.CreatedRouteKeys.Count; index++)
        {
            var key = result.CreatedRouteKeys[index];
            Assert.Equal(date, package.GetRouteDateRange(key).From);
            Assert.Equal(date, package.GetRouteDateRange(key).To);
            var end = package.GetStops(key).Last();
            Assert.True(end.IsEndStop);
            Assert.Equal(index == 0, end.RouteChangeEnabled);
            if (index == 0)
            {
                Assert.Equal(result.CreatedRouteKeys[2], end.SelectedLineCourseTrip);
            }
        }
    }

    private static UmlaufImportPlanner.TripSpec Trip(string number, string from, string to, string start, string end) =>
        new(UmlaufImportPlanner.Direction.Hin, number, start, RouteNameOverride: $"SEV {from} → {to}", EndTime: end,
            PreparedStops: [new RouteStopItem { Name = from, Time = start }, new RouteStopItem { Name = to, Time = end }],
            FromStation: from, ToStation: to);
}
