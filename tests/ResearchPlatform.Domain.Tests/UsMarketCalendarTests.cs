using ResearchPlatform.Domain.Common;

namespace ResearchPlatform.Domain.Tests;

public sealed class UsMarketCalendarTests
{
    [Fact]
    public void IsNyseHoliday_IdentifiesMajorHolidaysAndSpecialClosures()
    {
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 1, 1)));   // New Year's Day
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 1, 19)));  // MLK Day
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 2, 16)));  // Presidents' Day
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 4, 3)));   // Good Friday
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 5, 25)));  // Memorial Day
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 6, 19)));  // Juneteenth
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 7, 3)));   // Jul 4 observed
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 9, 7)));   // Labor Day
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 11, 26))); // Thanksgiving
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 12, 25))); // Christmas
        Assert.True(UsMarketCalendar.IsNyseHoliday(new DateOnly(2025, 1, 9)));   // Special closure

        Assert.False(UsMarketCalendar.IsNyseHoliday(new DateOnly(2026, 4, 2)));
        Assert.False(UsMarketCalendar.IsNyseHoliday(new DateOnly(2021, 6, 18))); // Pre-2022 Juneteenth not observed
    }

    [Fact]
    public void IsLastTradingDayOfWeek_HandlesGoodFridayAndObservedFridayHolidays()
    {
        // Good Friday 2026-04-03 -> Holy Thursday 2026-04-02 is last trading day of week.
        Assert.True(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2026, 4, 2)));
        Assert.False(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2026, 4, 3)));

        // Good Friday 2027-03-26 -> Holy Thursday 2027-03-25 is last trading day of week.
        Assert.True(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2027, 3, 25)));
        Assert.False(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2027, 3, 26)));

        // July 3, 2026 observed -> Thursday July 2 is last trading day of week.
        Assert.True(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2026, 7, 2)));
        Assert.False(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2026, 7, 3)));

        // Normal week: Thursday is NOT last trading day, Friday IS.
        Assert.False(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2026, 4, 9)));
        Assert.True(UsMarketCalendar.IsLastTradingDayOfWeek(new DateOnly(2026, 4, 10)));
    }
}
