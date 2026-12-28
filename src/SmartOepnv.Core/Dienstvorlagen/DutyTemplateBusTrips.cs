using System.Globalization;

namespace SmartOepnv.Core.Dienstvorlagen;

public static class DutyTemplateBusTrips
{
    internal static bool HasOrderedTimes(IEnumerable<string> times)
    {
        int? start = null;
        var previous = 0;
        foreach (var time in times)
        {
            var minutes = DutyTemplateCalculator.ParseMinutes(time)!.Value;
            start ??= minutes;
            var afterMidnight = minutes < start.Value &&
                                DutyTemplateCalculator.SpansOperatingDayMidnight([start.Value, minutes]);
            var elapsed = DutyTemplateCalculator.ToOperatingDaySortKey(minutes, afterMidnight) - start.Value;
            if (elapsed < previous)
            {
                return false;
            }

            previous = elapsed;
        }

        return previous > 0;
    }

    internal static void NumberAndLink(List<DutyTemplateImportRow> rows)
    {
        var busIndices = Enumerable.Range(0, rows.Count)
            .Where(index => rows[index].TripNumber == DutyTemplateErsatzfahrplanParser.BusColumn)
            .ToList();
        var usedNumbers = rows.Select(row => row.TripNumber).ToHashSet(StringComparer.Ordinal);
        var number = 0;
        foreach (var index in busIndices)
        {
            string tripNumber;
            do
            {
                tripNumber = (++number).ToString(CultureInfo.InvariantCulture);
            } while (!usedNumbers.Add(tripNumber));

            var trip = rows[index];
            rows[index] = trip with
            {
                TripNumber = tripNumber,
                ImportGroup = trip.ImportGroup.Replace("Fahrt BUS", $"Fahrt {tripNumber}", StringComparison.Ordinal)
            };
        }

        var busRows = busIndices.Select(index => rows[index]).ToList();
        foreach (var (from, to) in FindConnections(busRows))
        {
            var index = busIndices[from];
            var next = busRows[to];
            rows[index] = rows[index] with { Remark = $"Folgefahrt {next.TripNumber} um {next.FromTime}" };
        }
    }

    public static IReadOnlyList<(int From, int To)> FindConnections(IReadOnlyList<DutyTemplateImportRow> rows)
    {
        var minutes = rows.Select(row => DutyTemplateCalculator.ParseMinutes(row.FromTime)).ToArray();
        var ends = rows.Select(row => DutyTemplateCalculator.ParseMinutes(row.ToTime)).ToArray();
        var crossesMidnight = DutyTemplateCalculator.SpansOperatingDayMidnight(minutes.OfType<int>().ToList());
        var ordered = Enumerable.Range(0, rows.Count).Where(index => minutes[index].HasValue && ends[index].HasValue)
            .OrderBy(ServiceDeparture).ToList();
        var claimedDepartures = new HashSet<int>();
        var connections = new List<(int From, int To)>();
        foreach (var index in ordered.OrderBy(Arrival))
        {
            var trip = rows[index];
            var arrival = Arrival(index);
            var next = ordered.FirstOrDefault(candidate =>
                ServiceDeparture(candidate) > ServiceDeparture(index) && !claimedDepartures.Contains(candidate) &&
                ServiceDeparture(candidate) >= arrival &&
                !string.IsNullOrWhiteSpace(trip.ToStation) &&
                DutyTemplateStopNameHelper.StopsEqual(trip.ToStation, rows[candidate].FromStation), -1);
            if (next < 0)
            {
                continue;
            }

            claimedDepartures.Add(next);
            connections.Add((index, next));
        }

        return connections;

        int ServiceDeparture(int index) =>
            DutyTemplateCalculator.ToOperatingDaySortKey(minutes[index]!.Value, crossesMidnight);

        int Arrival(int index)
        {
            var departure = minutes[index]!.Value;
            var arrival = ends[index]!.Value;
            return ServiceDeparture(index) + (arrival - departure + 1440) % 1440;
        }
    }
}
