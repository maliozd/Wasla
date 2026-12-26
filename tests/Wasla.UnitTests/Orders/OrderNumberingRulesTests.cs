using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-358, without a database: which sequence a number comes from around 05:00 and midnight Turkey time, when a changed
/// choice starts to apply, and which codes people read. Turkey is UTC+3 all year.
/// </summary>
public sealed class OrderNumberingRulesTests
{
    private const OrderNumberingMode Keep = OrderNumberingMode.KeepCounting;
    private const OrderNumberingMode Daily = OrderNumberingMode.RestartDaily;

    [Theory]
    // Both sides of 05:00 Turkey time.
    [InlineData("2026-12-26T01:59:59Z", 20261225)]
    [InlineData("2026-12-26T02:00:00Z", 20261226)]
    // Both sides of midnight Turkey time: the night belongs to the day before.
    [InlineData("2026-12-26T20:59:59Z", 20261226)]
    [InlineData("2026-12-26T21:00:00Z", 20261226)]
    // Over a month and a year.
    [InlineData("2027-01-01T01:59:59Z", 20261231)]
    [InlineData("2027-01-01T02:00:00Z", 20270101)]
    public void ADailySequence_RunsFrom0500To0500TurkeyTime(string utcNow, int expected)
    {
        Assert.Equal(expected, OrderNumbering.SequenceAt(Daily, Utc(utcNow)));
        Assert.Equal(OrderNumbering.CountingOnSequence, OrderNumbering.SequenceAt(Keep, Utc(utcNow)));
    }

    [Theory]
    [InlineData("2026-12-26T01:59:59Z", "2026-12-26T02:00:00Z")]
    [InlineData("2026-12-26T02:00:00Z", "2026-12-27T02:00:00Z")]
    [InlineData("2026-12-26T21:30:00Z", "2026-12-27T02:00:00Z")]
    public void TheNextRestart_IsTheFirst0500After(string utcNow, string expected) =>
        Assert.Equal(Utc(expected), OrderNumbering.NextRestartUtc(Utc(utcNow)));

    [Theory]
    [InlineData(Keep, Daily)]
    [InlineData(Daily, Keep)]
    public void AChange_WaitsForTheNext0500_InBothDirections(OrderNumberingMode from, OrderNumberingMode to)
    {
        var chosenAt = Utc("2026-12-26T12:00:00Z");
        var start = Utc("2026-12-27T02:00:00Z");

        var choice = new OrderNumberingChoice(from, from, null).Choose(to, chosenAt);

        Assert.Equal(to, choice.Mode);
        Assert.Equal(start, choice.PendingChangeAt(chosenAt));
        Assert.Equal(from, choice.ModeAt(start.AddTicks(-1)));
        Assert.Equal(to, choice.ModeAt(start));
        Assert.Null(choice.PendingChangeAt(start));
    }

    [Fact]
    public void ChoosingWhatAppliesNow_TakesTheWaitingChangeBack_AndTheSameChoiceKeepsItsTime()
    {
        var chosenAt = Utc("2026-12-26T12:00:00Z");
        var waiting = OrderNumberingChoice.Default.Choose(Daily, chosenAt);

        // Saving the same choice again, even after midnight, does not move its start.
        Assert.Equal(waiting, waiting.Choose(Daily, Utc("2026-12-26T23:00:00Z")));

        var takenBack = waiting.Choose(Keep, chosenAt.AddMinutes(1));
        Assert.Equal(Keep, takenBack.ModeAt(Utc("2026-12-28T12:00:00Z")));
        Assert.Null(takenBack.PendingChangeAt(chosenAt.AddMinutes(1)));
    }

    [Theory]
    [InlineData(47, "11979932505", "1E1", null, "47", "11979932505 · 1E1")]
    [InlineData(47, "11979932505", null, null, "47", "11979932505")]
    // A short code that equals the number is not shown twice.
    [InlineData(47, "4D5AC", "4D5AC", null, "47", "4D5AC")]
    // Without an order number the platform's id stands in, so the own number never stands alone.
    [InlineData(47, "", "1E1", "pkg-9", "47", "pkg-9 · 1E1")]
    [InlineData(999999, "11979932505", "1E1", null, "999999", "11979932505 · 1E1")]
    // Without an own number the order reads as before: the platform's number alone, the short code stays away.
    [InlineData(null, "11979932505", "1E1", null, "11979932505", null)]
    public void TheOwnNumber_StandsAboveThePlatformsCodes(
        int? own, string code, string? shortCode, string? externalId, string main, string? platformLine)
    {
        var codes = OrderCodeDisplay.For(own, code, shortCode, externalId);

        Assert.Equal(main, codes.Main);
        Assert.Equal(platformLine, codes.PlatformLine);
        Assert.Equal(platformLine is null ? main : $"{main} · {platformLine}", codes.Line);
    }

    [Theory]
    [InlineData("47", 47)]
    [InlineData(" 47 ", 47)]
    [InlineData("047", null)]
    [InlineData("0", null)]
    [InlineData("1E1", null)]
    [InlineData("-47", null)]
    [InlineData("11979932505", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyPlainDigits_AreSearchedAsAnOwnNumber(string? search, int? expected) =>
        Assert.Equal(expected, OrderCodeDisplay.SearchNumber(search));

    private static DateTime Utc(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
}
