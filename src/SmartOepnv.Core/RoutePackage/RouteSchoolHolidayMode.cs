namespace SmartOepnv.Core.RoutePackage;

/// <summary>
/// Ferienbindung eines Plans. Ohne Auswahl gilt der Plan an jedem gewählten Verkehrstag.
/// </summary>
public enum RouteSchoolHolidayMode
{
    Always = 0,
    OnlySchoolHolidays = 1,
    OnlyOutsideSchoolHolidays = 2
}

public static class RouteSchoolHolidayModeText
{
    public const string HolidaysLabel = "Schulferien";
    public const string OutsideLabel = "außerhalb";

    public static string ToId(RouteSchoolHolidayMode mode) => mode switch
    {
        RouteSchoolHolidayMode.OnlySchoolHolidays => "holidays",
        RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays => "schoolDays",
        _ => string.Empty
    };

    public static RouteSchoolHolidayMode ParseId(string? id)
    {
        if (string.Equals(id, "always", StringComparison.OrdinalIgnoreCase))
        {
            return RouteSchoolHolidayMode.Always;
        }

        if (string.Equals(id, "holidays", StringComparison.OrdinalIgnoreCase))
        {
            return RouteSchoolHolidayMode.OnlySchoolHolidays;
        }

        if (string.Equals(id, "schoolDays", StringComparison.OrdinalIgnoreCase))
        {
            return RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays;
        }

        return RouteSchoolHolidayMode.Always;
    }

    public static string DisplayLabel(RouteSchoolHolidayMode mode) => mode switch
    {
        RouteSchoolHolidayMode.OnlySchoolHolidays => HolidaysLabel,
        RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays => OutsideLabel,
        _ => string.Empty
    };

    public static RouteSchoolHolidayMode ParseLabel(string? label)
    {
        var text = (label ?? string.Empty).Trim();
        if (text.Equals(HolidaysLabel, StringComparison.OrdinalIgnoreCase) ||
            text.Equals("nur Schulferien", StringComparison.OrdinalIgnoreCase))
        {
            return RouteSchoolHolidayMode.OnlySchoolHolidays;
        }

        if (text.Equals(OutsideLabel, StringComparison.OrdinalIgnoreCase) ||
            text.Equals("außerhalb der Schulferien", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("ausserhalb", StringComparison.OrdinalIgnoreCase))
        {
            return RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays;
        }

        return RouteSchoolHolidayMode.Always;
    }

    /// <summary>
    /// Zwei Pläne derselben Fahrt dürfen nebeneinander bestehen, wenn einer nur in den Ferien
    /// und der andere nur außerhalb gilt. „Immer“ überschneidet sich mit beiden.
    /// </summary>
    public static bool Overlaps(RouteSchoolHolidayMode left, RouteSchoolHolidayMode right) =>
        left == RouteSchoolHolidayMode.Always ||
        right == RouteSchoolHolidayMode.Always ||
        left == right;

    public static bool Applies(RouteSchoolHolidayMode mode, bool schoolHoliday) => mode switch
    {
        RouteSchoolHolidayMode.OnlySchoolHolidays => schoolHoliday,
        RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays => !schoolHoliday,
        _ => true
    };
}
