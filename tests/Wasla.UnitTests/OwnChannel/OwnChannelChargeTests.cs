using Wasla.Application.OwnChannel;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>WAS-410: from which payment on the own order page is charged.</summary>
public sealed class OwnChannelChargeTests
{
    [Theory]
    // The payment day comes later in the month, or has passed: the next one holds the price.
    [InlineData("2027-01-10", "2027-01-20", "2027-01-20")]
    [InlineData("2027-01-25", "2027-01-20", "2027-02-20")]
    // Published on the payment day itself: that payment was without the price.
    [InlineData("2027-01-20", "2027-01-20", "2027-02-20")]
    // The known day may be long past or ahead.
    [InlineData("2027-03-05", "2026-11-03", "2027-04-03")]
    [InlineData("2026-12-30", "2027-06-15", "2027-01-15")]
    // A payment on the 31st is the last day of a shorter month, and the 31st again after it.
    [InlineData("2027-02-10", "2026-12-31", "2027-02-28")]
    [InlineData("2027-02-28", "2026-12-31", "2027-03-31")]
    public void AMonthlyPlan_IsChargedWithItsNextPayment(string published, string paymentDay, string expected) =>
        Assert.Equal(Day(expected), OwnChannelCharge.StartsAt(Day(published), paysYearly: false, Day(paymentDay)));

    [Fact]
    public void AnUnknownPaymentDay_IsSaidAsUnknown() =>
        Assert.Null(OwnChannelCharge.StartsAt(Day("2027-01-10"), paysYearly: false, null));

    [Fact]
    public void AYearlyPlan_IsFreeForTheFirstMonth() =>
        Assert.Equal(Day("2027-02-10"), OwnChannelCharge.StartsAt(Day("2027-01-10"), paysYearly: true, Day("2027-09-01")));

    private static DateTime Day(string day) => DateTime.Parse(day, System.Globalization.CultureInfo.InvariantCulture);
}
