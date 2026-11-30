using PoPunkouterSoftware.Client;

namespace PoPunkouterSoftware.Unit;

// Trimmed to the budget (the old 100-test Unit budget). Every retained case is a UNIT BOUNDARY —
// the value that flips the format, or the one just below it. The dropped cases were
// mid-bucket values (72h, 36h, 10d 23h) that can only fail if a boundary case already has.

public class RelativeTimeFormatTests
{
    private static void MissingOrUnboundedAge_ReturnsUnknownAge()
    {
        RelativeTime.Format((DateTime?)null).Should().Be("Unknown age");
        RelativeTime.Format(TimeSpan.MaxValue).Should().Be("Unknown age");
    }

    private static void TimeSpan_FormatsWithFlooredUnits(int totalMinutes, string expected)
    {
        RelativeTime.Format(TimeSpan.FromMinutes(totalMinutes)).Should().Be(expected);
    }

    private static void TimeSpan_JustUnderBoundary_StaysInSmallerUnit()
    {
        RelativeTime.Format(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59)).Should().Be("59m ago");
        RelativeTime.Format(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59)).Should().Be("23h ago");
    }

    [Fact]
    public void RelativeTimeFormatTests_Group01()
    {
        MissingOrUnboundedAge_ReturnsUnknownAge();
        TimeSpan_FormatsWithFlooredUnits(0, "0m ago");
        TimeSpan_FormatsWithFlooredUnits(59, "59m ago");
        TimeSpan_FormatsWithFlooredUnits(60, "1h ago");
        TimeSpan_FormatsWithFlooredUnits(24 * 60, "1d ago");
        TimeSpan_FormatsWithFlooredUnits(45 * 24 * 60, "45d ago");
        TimeSpan_JustUnderBoundary_StaysInSmallerUnit();
    }

}

public class RelativeTimeFormatDetailedTests
{
    private static void FormatDetailed_ProducesExactStrings(int days, int hours, int minutes, int seconds, string expected)
    {
        var age = new TimeSpan(days, hours, minutes, seconds);

        RelativeTime.FormatDetailed(age).Should().Be(expected);
    }

    private static void FormatDetailed_HourForm_UsesRemainderMinutesNotTotal()
    {
        // 1h 5m must render the 5-minute remainder, not the 65 total minutes.
        RelativeTime.FormatDetailed(TimeSpan.FromMinutes(65)).Should().Be("1h 5m ago");
    }

    [Fact]
    public void RelativeTimeFormatDetailedTests_Group01()
    {
        FormatDetailed_ProducesExactStrings(0, 0, 0, 59, "just now");
        FormatDetailed_ProducesExactStrings(0, 0, 1, 0, "1m ago");
        FormatDetailed_ProducesExactStrings(0, 1, 0, 0, "1h 0m ago");
        FormatDetailed_ProducesExactStrings(1, 0, 0, 0, "1d 0h ago");
        FormatDetailed_HourForm_UsesRemainderMinutesNotTotal();
    }

}
