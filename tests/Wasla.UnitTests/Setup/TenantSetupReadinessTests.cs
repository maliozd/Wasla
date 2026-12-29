using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Setup;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Setup;

public sealed class TenantSetupReadinessTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, true, "store", true, true, true)]
    [InlineData(FoodPlatform.TrendyolYemek, true, "store", false, true, false)]
    [InlineData(FoodPlatform.TrendyolYemek, true, "store", true, false, false)]
    [InlineData(FoodPlatform.TrendyolYemek, false, "store", true, true, false)]
    [InlineData(FoodPlatform.TrendyolYemek, true, " ", true, true, false)]
    // Connected by its link or code: the restaurant's connection holds no credentials (WAS-328).
    [InlineData(FoodPlatform.Yemeksepeti, true, "wasla-store", false, false, true)]
    [InlineData(FoodPlatform.Yemeksepeti, false, "wasla-store", false, false, false)]
    [InlineData(FoodPlatform.Yemeksepeti, true, " ", false, false, false)]
    public void ThePlatformStep_NeedsAnActiveConnectionWithWhatItsPlatformNeeds(
        FoodPlatform platform, bool active, string store, bool key, bool secret, bool done) =>
        Assert.Equal(done, Evaluate([new PlatformConnectionFact(platform, active, store, key, secret)], []).Platform.IsComplete);

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(0, true, true)]
    [InlineData(-3, true, false)] // the computer is off since then: still connected once
    public void ThePrinterStep_IsDoneOncePrintBridgeHasConnected(int? lastSeenDays, bool done, bool connectedNow)
    {
        var status = Evaluate([], [new PrintingDeviceFact(true, lastSeenDays is { } days ? Now.AddDays(days) : null)]);

        Assert.Equal((done, connectedNow), (status.Printer.IsComplete, status.PrinterConnectedNow));
    }

    [Fact]
    public void FactsThatCouldNotBeRead_AreNeitherDoneNorMissing()
    {
        var status = TenantSetupReadiness.Evaluate(new TenantSetupFacts(new PlatformConnectionFacts(false, []), new PrintingSetupFacts(false, [])), Now);

        Assert.False(status.IsReady);
        Assert.False(status.Platform.IsMissing || status.Printer.IsMissing || status.Platform.IsComplete || status.Printer.IsComplete);
    }

    private static TenantSetupStatus Evaluate(PlatformConnectionFact[] connections, PrintingDeviceFact[] devices) =>
        TenantSetupReadiness.Evaluate(new TenantSetupFacts(new PlatformConnectionFacts(true, connections), new PrintingSetupFacts(true, devices)), Now);
}
