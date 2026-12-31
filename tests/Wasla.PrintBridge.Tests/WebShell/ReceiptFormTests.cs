using Wasla.PrintBridge.Hosting;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.WebShell;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>
/// How the app finds out whether a printer takes receipts as pictures, and for which paper (WAS-332). The driver is replaced
/// by its answer; what two real drivers answer is in <see cref="ADriversPaper_DecidesTheForm"/>.
/// </summary>
public sealed class ReceiptFormTests
{
    private readonly FakeStatusSource _engine = new();
    private readonly List<string> _asked = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(71.95, 203, ReceiptForms.Mm80)] // an 80 mm printer: 576 dots
    [InlineData(48.05, 203, ReceiptForms.Mm58)] // a 58 mm printer: 384 dots
    [InlineData(80, 203, ReceiptForms.Mm80)] // drivers that call the whole paper printable
    [InlineData(58, 203, ReceiptForms.Mm58)]
    [InlineData(72, 180, null)] // an 80 mm printer of 512 dots: a picture of 576 would lose its edge
    [InlineData(210, 600, null)] // an office printer
    [InlineData(203.2, 203, null)]
    [InlineData(64, 203, null)]
    [InlineData(0, 0, null)]
    public void ADriversPaper_DecidesTheForm(double printableMillimetres, int dotsPerInch, string? form) =>
        Assert.Equal(form, PrinterPaperProbe.FormFor(printableMillimetres, dotsPerInch));

    [Fact]
    public async Task APrinterThatDoesNotExist_HasNoForm() =>
        Assert.Null(await PrinterPaperProbe.FindFormAsync("Receipt Printer (absent)", Ct));

    /// <summary>A printer just chosen gets the form of its paper; what the user says himself, or has said before, comes first.</summary>
    [Theory]
    [InlineData("Kitchen", null, null, ReceiptForms.Mm80)]
    [InlineData("POS-58", null, null, ReceiptForms.Mm80)]
    [InlineData("POS-58", ReceiptForms.Text, null, null)]
    [InlineData("POS-58", ReceiptForms.Mm58, ReceiptForms.Text, ReceiptForms.Text)]
    [InlineData("Kitchen", ReceiptForms.Text, ReceiptForms.Mm58, ReceiptForms.Mm58)]
    public async Task ChoosingAPrinter_AsksItsDriver_UnlessTheFormIsKnown(string printer, string? saved, string? chosen, string? sent)
    {
        Save(saved);

        Assert.Null(await new EnginePrinterSettings(_engine, Find(ReceiptForms.Mm80)).SavePrinterAsync(printer, autoCut: false, chosen, Ct));

        Assert.Equal([sent], _engine.SavedReceiptForms);
        Assert.Equal(sent == ReceiptForms.Mm80 ? 1 : 0, _asked.Count);
    }

    /// <summary>Back to a printer whose form was chosen earlier: its driver is not asked, so the choice is not overwritten.</summary>
    [Fact]
    public async Task GoingBackToAPrinter_KeepsWhatTheUserChoseForIt()
    {
        Save(ReceiptForms.Mm80, printer: "Kitchen", others: [new("POS-58", ReceiptForms.Text)]);

        Assert.Null(await new EnginePrinterSettings(_engine, Find(ReceiptForms.Mm80)).SavePrinterAsync("POS-58", autoCut: false, receiptForm: null, Ct));

        Assert.Equal([null], _engine.SavedReceiptForms);
        Assert.Empty(_asked);
    }

    private void Save(string? form, string printer = "POS-58", IReadOnlyList<PrinterReceiptForm>? others = null)
    {
        var holder = new PrintBridgeSettingsHolder();
        holder.Replace(
            new WaslaOptions(),
            new PrintBridgeOptions
            {
                PrinterName = printer,
                ReceiptForm = form ?? string.Empty,
                ReceiptFormPrinterName = form is null ? string.Empty : printer,
                OtherReceiptForms = others ?? []
            },
            new UiOptions());
        _engine.Settings = holder;
    }

    private Func<string, CancellationToken, Task<string?>> Find(string? found) => (printer, _) =>
    {
        _asked.Add(printer);
        return Task.FromResult(found);
    };
}
