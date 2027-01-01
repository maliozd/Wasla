using System.Globalization;
using Wasla.Application.Abstractions.Printing;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>The sample receipt beside the receipt settings (WAS-396), drawn by the renderer of the printed receipt.</summary>
[Collection(ProcessCultureCollection.Name)]
public sealed class ShellReceiptSampleTests : IDisposable
{
    private static readonly ShellReceiptSettings Everything =
        new(string.Empty, ReceiptFieldNames.All, "tr", string.Empty, "Yine bekleriz", ReceiptTextSizes.Normal);

    private readonly CultureScope _cultureScope = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => _cultureScope.Dispose();

    /// <summary>A part that looks the same with and without its tick would tell the user that the tick does nothing.</summary>
    [Theory]
    [InlineData("tr-TR", "tr")]
    [InlineData("en-US", "en")]
    [InlineData("ar-SA", "ar")]
    [InlineData("ru-RU", "ru")]
    public void EveryPartThatCanBeSwitchedOff_IsOnIt_InEveryLanguage(string culture, string language)
    {
        var sample = Sample(culture);
        var settings = Everything with { Language = language };
        var all = sample.Draw(settings, ReceiptForms.Mm80, "Lale Lokantası");

        foreach (var field in ReceiptFieldNames.All)
        {
            var without = sample.Draw(settings with { Shown = [.. ReceiptFieldNames.All.Where(f => f != field)] }, ReceiptForms.Mm80, "Lale Lokantası");

            Assert.False(all.Picture!.Dots.AsSpan().SequenceEqual(without.Picture!.Dots), $"{culture}: {field} is not on the picture.");
            // Only the picture has the logo.
            Assert.True(field == ReceiptFieldNames.WaslaLogo == (all.Text == without.Text), $"{culture}: {field} on the text receipt.");
        }
    }

    [Fact]
    public void ItIsMadeForTheChosenPaper_InTheChosenSize_WithTheTextsOfTheSettings()
    {
        var sample = Sample("tr-TR");
        var wide = sample.Draw(Everything, ReceiptForms.Mm80, "Lale Lokantası");
        var text = sample.Draw(Everything with { HeaderText = "Lale Kebap" }, ReceiptForms.Text, "Lale Lokantası");

        Assert.Equal((576, 384), (wide.Picture!.Width, sample.Draw(Everything, ReceiptForms.Mm58, null).Picture!.Width));
        Assert.True(sample.Draw(Everything with { TextSize = ReceiptTextSizes.ExtraLarge }, ReceiptForms.Mm80, null).Picture!.Height > wide.Picture.Height);
        Assert.Null(text.Picture);
        Assert.Contains("Lale Lokantasi", wide.Text, StringComparison.Ordinal);
        Assert.Contains("Lale Kebap", text.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Lale Lokantasi", text.Text, StringComparison.Ordinal);
        Assert.Contains("Yine bekleriz", text.Text, StringComparison.Ordinal);
        // The text receipt has the time of the PC's own clock zone, the picture always Turkey's.
        var received = new DateTime(2026, 12, 31, 16, 42, 0, DateTimeKind.Utc).ToLocalTime();
        Assert.Contains(received.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture), text.Text, StringComparison.Ordinal);
    }

    /// <summary>The page looks for the first difference between two pictures, so the clock may not make one.</summary>
    [Fact]
    public void TheSameSettings_MakeTheSameReceipt_LaterToo()
    {
        var sample = Sample("tr-TR");
        var before = sample.Draw(Everything, ReceiptForms.Mm80, "Lale Lokantası");

        _clock.Now += TimeSpan.FromHours(3);

        Assert.Equal(before.Picture!.Dots, sample.Draw(Everything, ReceiptForms.Mm80, "Lale Lokantası").Picture!.Dots);
    }

    private ShellReceiptSample Sample(string culture) => new(new PrintBridgeLocalizer(Culture(culture)), _clock);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
