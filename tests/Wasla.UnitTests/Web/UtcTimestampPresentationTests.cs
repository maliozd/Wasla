using System.Globalization;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Web;

public sealed class UtcTimestampPresentationTests
{
    // How SQL Server datetime2 values arrive: the stored UTC value with DateTimeKind.Unspecified. The stored evening is
    // already the next day in Turkey.
    private static readonly DateTime Stored = new(2026, 10, 6, 21, 30, 15, DateTimeKind.Unspecified);
    private static readonly DateTime StoredUtc = DateTime.SpecifyKind(Stored, DateTimeKind.Utc);

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void TurkeyDisplay_IsThreeHoursAheadOfTheStoredTime_InTheCurrentCulturesFormat(string cultureName) =>
        InCulture(cultureName, () =>
        {
            var expected = new DateTime(2026, 10, 7, 0, 30, 15).ToString("g", CultureInfo.CurrentCulture);

            Assert.Equal(expected, UtcTimestampPresentation.ToTurkeyDisplay(Stored));
            Assert.Equal(expected, UtcTimestampPresentation.ToTurkeyDisplay(StoredUtc));
        });

    // Exact short patterns differ between ICU versions (for example "7.10.2026" or "07.10.2026"), so these check the
    // culture's day/month order and the Turkey clock time rather than one pattern.
    [Theory]
    [InlineData("tr-TR", "7.10.2026", "00:30")]
    [InlineData("en-US", "10/7/2026", "12:30")]
    [InlineData("ru-RU", "7.10.2026", "0:30")]
    public void TurkeyDisplay_ShowsTheCultureDateOrderAndTheTurkeyClockTime(string cultureName, string date, string time) =>
        InCulture(cultureName, () =>
        {
            var text = UtcTimestampPresentation.ToTurkeyDisplay(Stored);

            Assert.Contains(date, text, StringComparison.Ordinal);
            Assert.Contains(time, text, StringComparison.Ordinal);
        });

    [Fact]
    public void LocalKindValue_IsConverted_NeverShownAsServerLocalTime() =>
        InCulture("en-US", () =>
        {
            var local = StoredUtc.ToLocalTime();

            Assert.Equal(UtcTimestampPresentation.ToTurkeyDisplay(StoredUtc), UtcTimestampPresentation.ToTurkeyDisplay(local));
            Assert.Equal("2026-10-06T21:30:15.0000000Z", UtcTimestampPresentation.ToIso(local));
        });

    [Fact]
    public void Iso_IsInvariantRoundTripUtc_ForTimeDatetimeAndSorting() =>
        InCulture("ar-SA", () =>
        {
            Assert.Equal("2026-10-06T21:30:15.0000000Z", UtcTimestampPresentation.ToIso(Stored));
            Assert.Equal("2026-10-06T21:30:15.0000000Z", UtcTimestampPresentation.ToIso(StoredUtc));
        });

    private static void InCulture(string cultureName, Action check)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            check();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
