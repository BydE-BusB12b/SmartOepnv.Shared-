using SmartOepnv.Core.Dienstvorlagen;
using SmartOepnv.Core.RoutePackage;
using Xunit;

namespace SmartOepnv.Core.Tests;

public class SchoolHolidayTests
{
    [Fact]
    public void Holiday_modes_overlap_only_when_one_applies_always()
    {
        Assert.True(RouteSchoolHolidayModeText.Overlaps(
            RouteSchoolHolidayMode.Always,
            RouteSchoolHolidayMode.OnlySchoolHolidays));
        Assert.False(RouteSchoolHolidayModeText.Overlaps(
            RouteSchoolHolidayMode.OnlySchoolHolidays,
            RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays));
        Assert.True(RouteSchoolHolidayModeText.Applies(RouteSchoolHolidayMode.Always, schoolHoliday: true));
        Assert.True(RouteSchoolHolidayModeText.Applies(RouteSchoolHolidayMode.OnlySchoolHolidays, schoolHoliday: true));
        Assert.False(RouteSchoolHolidayModeText.Applies(RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays, schoolHoliday: true));
    }

    [Fact]
    public void Display_key_keeps_holiday_plans_apart()
    {
        var route = new RouteDefinition("Schulbus", "697/30", "1");
        var days = new[] { DutyOperatingDay.Monday };
        var always = RouteDisplayHelper.ToDisplayStringWithOperatingDays(route, days);
        var holidays = RouteDisplayHelper.ToDisplayStringWithOperatingDays(
            route, days, RouteSchoolHolidayMode.OnlySchoolHolidays);
        var outside = RouteDisplayHelper.ToDisplayStringWithOperatingDays(
            route, days, RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays);

        Assert.Contains("Ferien: Schulferien", holidays, StringComparison.Ordinal);
        Assert.Contains("Ferien: außerhalb", outside, StringComparison.Ordinal);
        Assert.False(RouteDisplayHelper.RouteKeysMatchSameSchedule(holidays, outside));
        Assert.False(RouteDisplayHelper.RouteKeysMatchSameSchedule(always, holidays));
        Assert.Equal(RouteSchoolHolidayMode.OnlySchoolHolidays, RouteDisplayHelper.GetSchoolHolidayMode(holidays));
    }

    [Fact]
    public void Same_trip_may_exist_once_for_holidays_and_once_outside()
    {
        var package = EditableRoutePackage.FromJson("""{"routes":[]}""");
        var route = new RouteDefinition("Schulbus", "697/30", "1");
        var days = new[] { DutyOperatingDay.Monday, DutyOperatingDay.Tuesday };

        Assert.True(package.TryAddRoute(
            route, days, null, out _, out var firstError,
            schoolHolidayMode: RouteSchoolHolidayMode.OnlySchoolHolidays));
        Assert.Null(firstError);
        Assert.True(package.TryAddRoute(
            route, days, null, out _, out var secondError,
            schoolHolidayMode: RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays));
        Assert.Null(secondError);
        Assert.False(package.TryAddRoute(
            route, days, null, out _, out _,
            schoolHolidayMode: RouteSchoolHolidayMode.Always));
    }

    [Fact]
    public void Holiday_period_contains_inclusive_dates()
    {
        var periods = new[]
        {
            new NrwSchoolHolidayPeriod("Weihnachten", new DateOnly(2026, 12, 23), new DateOnly(2027, 1, 6))
        };
        Assert.True(NrwSchoolHolidayStore.IsSchoolHoliday(new DateOnly(2026, 12, 25), periods));
        Assert.False(NrwSchoolHolidayStore.IsSchoolHoliday(new DateOnly(2026, 12, 22), periods));
    }
}
