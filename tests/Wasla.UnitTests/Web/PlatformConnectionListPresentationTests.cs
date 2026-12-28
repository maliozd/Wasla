using System.Xml.Linq;
using Wasla.Application.PlatformConnections;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Web;

/// <summary>How the Platform Connections screens name each state (WAS-321): resource keys and a colour family, never an enum.</summary>
public sealed class PlatformConnectionListPresentationTests
{
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    [Fact]
    public void EveryState_HasItsOwnWordColourAndAction_AndOnlyAnErrorAsksForAFix()
    {
        var looks = Enum.GetValues<PlatformConnectionListState>().ToDictionary(s => s, PlatformConnectionListPresentation.Look);

        Assert.Equal(looks.Count, looks.Values.Select(l => l.LabelKey).Distinct().Count());
        Assert.Equal("success", looks[PlatformConnectionListState.Ready].Tone);
        Assert.Equal("danger", looks[PlatformConnectionListState.Error].Tone);
        Assert.Equal("neutral", looks[PlatformConnectionListState.Paused].Tone);
        Assert.Equal("info", looks[PlatformConnectionListState.AwaitingFirstSync].Tone);

        Assert.True(looks[PlatformConnectionListState.Error].PrimaryAction);
        Assert.NotNull(looks[PlatformConnectionListState.Error].NextStepKey);
        foreach (var state in new[] { PlatformConnectionListState.Ready, PlatformConnectionListState.Paused, PlatformConnectionListState.AwaitingFirstSync })
        {
            Assert.False(looks[state].PrimaryAction);
            Assert.Null(looks[state].NextStepKey);
            Assert.Equal("PlatformConnections.Edit", looks[state].ActionKey);
        }
    }

    [Fact]
    public void EveryWordTheStatesCanShow_HasAValueInEverySupportedCulture()
    {
        var keys = PlatformConnectionListPresentation.StateResourceKeys()
            .Concat(Enum.GetValues<FoodPlatform>().Select(PlatformConnectionListPresentation.NameKey))
            .ToList();

        foreach (var culture in Cultures)
        {
            var values = Values(culture);
            foreach (var key in keys)
                Assert.False(string.IsNullOrWhiteSpace(values.GetValueOrDefault(key)), $"{key} has no {culture} value.");
        }
    }

    [Fact]
    public void TheTrendyolFormLabels_AreLocalized_AndNoHelpTextNamesAHeader()
    {
        var expected = new Dictionary<string, string>
        {
            ["tr-TR"] = "Cari numarası",
            ["en-US"] = "Supplier account number",
            ["ar-SA"] = "رقم الحساب الجاري",
            ["ru-RU"] = "Номер контрагента"
        };

        foreach (var culture in Cultures)
        {
            var values = Values(culture);
            Assert.Equal(expected[culture], values["PlatformConnections.SupplierId"]);
            foreach (var help in new[] { "PlatformConnections.SupplierIdHelp", "PlatformConnections.TrendyolStoreIdHelp" })
            {
                Assert.DoesNotContain("x-executor-user", values[help], StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Supplier Id", values[help], StringComparison.Ordinal);
            }
        }
    }

    private static Dictionary<string, string> Values(string culture) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty);
}
