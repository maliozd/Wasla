using System.Globalization;
using System.Xml.Linq;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The meal card logos (WAS-380): every brand has a file or is known to have none, the files hold shapes and colours only,
/// and the sentence around a logo is the sentence the receipt prints, in every language.
/// </summary>
public sealed class MealCardLogoTests
{
    /// <summary>Their own sites show the logo as a PNG or WebP only (2026-12-27); the screens write the name.</summary>
    private static readonly MealCardBrand[] WithoutLogo = [MealCardBrand.Tokenflex, MealCardBrand.IWallet];

    private static readonly string Folder = Path.GetDirectoryName(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "wwwroot", "favicon.ico"))!;

    private static readonly HashSet<string> Elements =
        ["svg", "g", "path", "polygon", "rect", "defs", "linearGradient", "stop", "mask", "use"];

    private static readonly HashSet<string> Attributes =
    [
        "xmlns", "viewBox", "width", "height", "d", "points", "fill", "fill-rule", "clip-rule", "opacity", "transform", "id", "x1", "y1", "x2", "y2",
        "offset", "stop-color", "gradientUnits", "gradientTransform", "mask", "href"
    ];

    [Fact]
    public void EveryBrand_HasALogo_OrIsKnownToHaveNone()
    {
        Assert.Equal(WithoutLogo, Enum.GetValues<MealCardBrand>().Where(b => MealCardLogos.Get(b) is null));
        // The restaurant's own order page offers the others (WAS-410).
        Assert.Equal(Enum.GetValues<MealCardBrand>().Except(WithoutLogo), OwnChannelMealCards.Brands.Order());
        var used = Enum.GetValues<MealCardBrand>().Select(MealCardLogos.Get).OfType<MealCardLogo>().Select(l => Path.GetFileName(l.Path)).Order();
        Assert.Equal(used, Directory.GetFiles(Path.Combine(Folder, "images", "meal-cards")).Select(f => Path.GetFileName(f)!).Order());
    }

    /// <summary>
    /// A list of what is allowed, so a script, an event attribute, an embedded picture or a link to another place cannot
    /// come in with a new file either.
    /// </summary>
    [Fact]
    public void TheFiles_HoldShapesAndColoursOnly_AndKeepTheirProportions()
    {
        foreach (var logo in Enum.GetValues<MealCardBrand>().Select(MealCardLogos.Get).OfType<MealCardLogo>())
        {
            var text = File.ReadAllText(Path.Combine(Folder, logo.Path.Replace("~/", string.Empty, StringComparison.Ordinal)));
            Assert.DoesNotContain("<!", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<?", text, StringComparison.Ordinal);
            var svg = XDocument.Parse(text).Root!;
            foreach (var element in svg.DescendantsAndSelf())
            {
                Assert.True(element.Name.NamespaceName == "http://www.w3.org/2000/svg" && Elements.Contains(element.Name.LocalName), $"{logo.Path}: <{element.Name}>");
                foreach (var attribute in element.Attributes())
                {
                    Assert.True(attribute.Name.NamespaceName.Length == 0 && Attributes.Contains(attribute.Name.LocalName), $"{logo.Path}: {attribute.Name}");
                    if (attribute.Name == "href")
                        Assert.StartsWith("#", attribute.Value, StringComparison.Ordinal);
                    else if (!attribute.IsNamespaceDeclaration)
                        Assert.True(!attribute.Value.Contains(':', StringComparison.Ordinal) && !attribute.Value.Replace("url(#", string.Empty, StringComparison.Ordinal).Contains("url", StringComparison.OrdinalIgnoreCase), $"{logo.Path}: {attribute}");
                }
            }

            var box = svg.Attribute("viewBox")!.Value.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            Assert.True(Math.Abs(logo.Width - (box[2] / box[3] * logo.Height)) <= 1, $"{logo.Path}: {logo.Width} x {logo.Height} is not the file's shape.");
        }
    }

    /// <summary>Each text names the brand once, so the logo has exactly one place, wherever the language puts it.</summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void TheSentence_HasOnePlaceForTheLogo(string culture)
    {
        foreach (var key in new[] { "MealCard.Card", "MealCard.Code", "MealCard.Mobile", "MealCard.Brand", "MealCard.AtPickup.Card", "MealCard.AtPickup.Code", "MealCard.AtPickup.Mobile", "MealCard.AtPickup.Brand", "OnlinePayment.Logo" })
            Assert.Equal(2, ReceiptPayloadCustomerTextTests.Resource(culture, "PaymentMethod." + key)!.Split("{0}").Length);

        string Text(string key) => ReceiptPayloadCustomerTextTests.Resource(culture, "PaymentMethod.OnlinePayment." + key)!;
        Assert.Equal(Text("Brand"), Text("Logo").Replace("{0}", "({0})", StringComparison.Ordinal));
    }
}
