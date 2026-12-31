namespace ResearchPlatform.Domain.Common;

/// <summary>
/// Deterministic US NYSE full-day holiday and trading-day calendar used by forward-run
/// scheduling (e.g. handling Good Friday / Thursday-close weeks under <c>--weekly-only</c>).
/// </summary>
public static class UsMarketCalendar
{
    private static readonly HashSet<DateOnly> SpecialClosures =
    [
        new DateOnly(2018, 12, 5), // National Day of Mourning (George H.W. Bush)
        new DateOnly(2025, 1, 9)   // National Day of Mourning (Jimmy Carter)
    ];

    public static bool IsNyseHoliday(DateOnly date)
    {
        if (SpecialClosures.Contains(date))
        {
            return true;
        }

        var year = date.Year;

        // New Year's Day (Jan 1; Sun -> Mon; Sat is NOT observed on preceding Dec 31 by NYSE).
        var newYears = new DateOnly(year, 1, 1);
        if (newYears.DayOfWeek == DayOfWeek.Sunday && date == newYears.AddDays(1))
        {
            return true;
        }

        if (newYears.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday && date == newYears)
        {
            return true;
        }

        // MLK Day: 3rd Monday in January.
        if (date == NthWeekdayOfMonth(year, 1, DayOfWeek.Monday, 3))
        {
            return true;
        }

        // Presidents' Day: 3rd Monday in February.
        if (date == NthWeekdayOfMonth(year, 2, DayOfWeek.Monday, 3))
        {
            return true;
        }

        // Good Friday: 2 days before Gregorian Easter Sunday.
        if (date == ComputeEasterSunday(year).AddDays(-2))
        {
            return true;
        }

        // Memorial Day: last Monday in May.
        if (date == LastWeekdayOfMonth(year, 5, DayOfWeek.Monday))
        {
            return true;
        }

        // Juneteenth: observed by NYSE starting in 2022.
        if (year >= 2022 && date == ObservedDate(new DateOnly(year, 6, 19)))
        {
            return true;
        }

        // Independence Day (Jul 4).
        if (date == ObservedDate(new DateOnly(year, 7, 4)))
        {
            return true;
        }

        // Labor Day: 1st Monday in September.
        if (date == NthWeekdayOfMonth(year, 9, DayOfWeek.Monday, 1))
        {
            return true;
        }

        // Thanksgiving Day: 4th Thursday in November.
        if (date == NthWeekdayOfMonth(year, 11, DayOfWeek.Thursday, 4))
        {
            return true;
        }

        // Christmas Day (Dec 25).
        if (date == ObservedDate(new DateOnly(year, 12, 25)))
        {
            return true;
        }

        return false;
    }

    public static bool IsTradingDay(DateOnly date) =>
        date.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday
        && !IsNyseHoliday(date);

    /// <summary>
    /// Returns <see langword="true"/> iff <paramref name="date"/> is an NYSE trading day and
    /// no later weekday in the same Monday–Friday week is an NYSE trading day (handles
    /// Good Friday / Thursday-close and observed Friday holidays such as July 3).
    /// </summary>
    public static bool IsLastTradingDayOfWeek(DateOnly date)
    {
        if (!IsTradingDay(date))
        {
            return false;
        }

        for (var next = date.AddDays(1); next.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday; next = next.AddDays(1))
        {
            if (IsTradingDay(next))
            {
                return false;
            }
        }

        return true;
    }

    private static DateOnly ObservedDate(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Saturday => date.AddDays(-1),
        DayOfWeek.Sunday => date.AddDays(1),
        _ => date
    };

    private static DateOnly NthWeekdayOfMonth(int year, int month, DayOfWeek weekday, int occurrence)
    {
        var first = new DateOnly(year, month, 1);
        var offset = ((int)weekday - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + (7 * (occurrence - 1)));
    }

    private static DateOnly LastWeekdayOfMonth(int year, int month, DayOfWeek weekday)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        var offset = ((int)last.DayOfWeek - (int)weekday + 7) % 7;
        return last.AddDays(-offset);
    }

    /// <summary>
    /// Anonymous Gregorian algorithm for Easter Sunday.
    /// </summary>
    private static DateOnly ComputeEasterSunday(int year)
    {
        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = ((19 * a) + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + (2 * e) + (2 * i) - h - k) % 7;
        var m = (a + (11 * h) + (22 * l)) / 451;
        var month = (h + l - (7 * m) + 114) / 31;
        var day = ((h + l - (7 * m) + 114) % 31) + 1;
        return new DateOnly(year, month, day);
    }
}
