using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartOepnv.Core.RoutePackage;

public sealed record NrwSchoolHolidayPeriod(string Name, DateOnly From, DateOnly To);

/// <summary>
/// NRW-Schulferien. Der Planer holt sie einmal im Kalenderjahr und legt sie lokal ab.
/// Die App bekommt dieselben Zeiträume mit dem Routenpaket.
/// </summary>
public static class NrwSchoolHolidayStore
{
    public const string RootFieldName = "nrwSchoolHolidays";
    public const string FileName = "nrw-school-holidays.json";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static NrwSchoolHolidaySnapshot? _cache;

    public static string StorePath =>
        Path.Combine(AppPaths.GetLocalDataDirectory("Planer"), FileName);

    public static NrwSchoolHolidaySnapshot Load()
    {
        lock (Gate)
        {
            if (_cache is not null)
            {
                return _cache;
            }

            _cache = ReadFile(StorePath) ?? new NrwSchoolHolidaySnapshot();
            return _cache;
        }
    }

    public static bool IsSchoolHoliday(DateOnly date) => Load().Contains(date);

    public static bool IsSchoolHoliday(DateOnly date, IReadOnlyList<NrwSchoolHolidayPeriod> periods) =>
        periods.Any(period => date >= period.From && date <= period.To);

    /// <summary>Holt die Ferien, wenn in diesem Kalenderjahr noch nicht geladen wurde.</summary>
    public static async Task<NrwSchoolHolidaySnapshot> EnsureCurrentYearAsync(CancellationToken cancellationToken = default)
    {
        var current = Load();
        var year = DateTime.Now.Year;
        if (current.FetchedYear == year && current.Periods.Count > 0)
        {
            return current;
        }

        try
        {
            var fetched = await FetchAsync(year, cancellationToken).ConfigureAwait(false);
            Save(fetched);
            return fetched;
        }
        catch
        {
            return current;
        }
    }

    public static async Task<NrwSchoolHolidaySnapshot> FetchAsync(int year, CancellationToken cancellationToken = default)
    {
        var url =
            "https://www.mehr-schulferien.de/api/v2.1/federal-states/nordrhein-westfalen/periods" +
            $"?start_date={year}-01-01&end_date={year + 1}-12-31";
        using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var periods = new List<NrwSchoolHolidayPeriod>();
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (!item.TryGetProperty("is_school_vacation", out var flag) || flag.ValueKind != JsonValueKind.True)
                {
                    continue;
                }

                var name = item.TryGetProperty("name", out var nameNode) ? nameNode.GetString() ?? "Ferien" : "Ferien";
                if (!DateOnly.TryParse(item.GetProperty("starts_on").GetString(), out var from) ||
                    !DateOnly.TryParse(item.GetProperty("ends_on").GetString(), out var to))
                {
                    continue;
                }

                periods.Add(new NrwSchoolHolidayPeriod(name, from, to));
            }
        }

        if (periods.Count == 0)
        {
            throw new InvalidOperationException("Keine NRW-Schulferien in der Antwort.");
        }

        return new NrwSchoolHolidaySnapshot
        {
            FetchedYear = year,
            FetchedAtUtc = DateTime.UtcNow,
            Periods = periods
                .OrderBy(period => period.From)
                .ThenBy(period => period.Name, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    public static void Save(NrwSchoolHolidaySnapshot snapshot)
    {
        lock (Gate)
        {
            _cache = snapshot;
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(StorePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
    }

    public static void WriteToRoot(JsonObject root, NrwSchoolHolidaySnapshot? snapshot = null)
    {
        snapshot ??= Load();
        if (snapshot.Periods.Count == 0)
        {
            return;
        }

        var arr = new JsonArray();
        foreach (var period in snapshot.Periods)
        {
            arr.Add(new JsonObject
            {
                ["name"] = period.Name,
                ["from"] = period.From.ToString("yyyy-MM-dd"),
                ["to"] = period.To.ToString("yyyy-MM-dd")
            });
        }

        root[RootFieldName] = arr;
    }

    public static List<NrwSchoolHolidayPeriod> ReadFromRoot(JsonObject root)
    {
        var result = new List<NrwSchoolHolidayPeriod>();
        if (root[RootFieldName] is not JsonArray arr)
        {
            return result;
        }

        foreach (var node in arr.OfType<JsonObject>())
        {
            if (!DateOnly.TryParse(node["from"]?.GetValue<string>(), out var from) ||
                !DateOnly.TryParse(node["to"]?.GetValue<string>(), out var to))
            {
                continue;
            }

            result.Add(new NrwSchoolHolidayPeriod(node["name"]?.GetValue<string>() ?? "Ferien", from, to));
        }

        return result;
    }

    private static NrwSchoolHolidaySnapshot? ReadFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<NrwSchoolHolidaySnapshot>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}

public sealed class NrwSchoolHolidaySnapshot
{
    public int FetchedYear { get; set; }

    public DateTime FetchedAtUtc { get; set; }

    public List<NrwSchoolHolidayPeriod> Periods { get; set; } = [];

    public bool Contains(DateOnly date) =>
        Periods.Any(period => date >= period.From && date <= period.To);
}
