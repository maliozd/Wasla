using Wasla.Web.Ui;

namespace Wasla.UnitTests.Orders;

/// <summary>The customer's note as the server writes it behind a product's name; order-item-note.test.js has the same cases for the Live Screen's cards.</summary>
public sealed class OrderItemNoteTextTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  \r\n\t ", null)]
    [InlineData("  Soğan olmasın ", "Soğan olmasın")]
    [InlineData("- Soğan olmasın", "Soğan olmasın")]
    [InlineData("–Soğan olmasın", "Soğan olmasın")]
    [InlineData("- — Soğan olmasın", "Soğan olmasın")]
    [InlineData("-\n- بدون بصل", "بدون بصل")]
    [InlineData("-1 ayran", "-1 ayran")]
    [InlineData("-", "-")]
    [InlineData("Az acılı - çok pişmiş", "Az acılı - çok pişmiş")]
    [InlineData("Acı olmasın\r\n\r\n  Bol limon", "Acı olmasın\nBol limon")]
    [InlineData("Az tuz \n Az yağ", "Az tuz\nAz yağ")]
    [InlineData("<b>Az</b> pişmiş", "<b>Az</b> pişmiş")]
    public void ANote_IsShownWithoutEmptyLinesAndWithoutADashOfItsOwnAtTheStart(string? note, string? shown) =>
        Assert.Equal(shown, OrderItemNoteText.Shown(note));
}
