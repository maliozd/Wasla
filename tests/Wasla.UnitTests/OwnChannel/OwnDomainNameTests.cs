using Wasla.Application.OwnChannel;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>WAS-424: what a restaurant types becomes a domain name, or nothing that could reach a registry or the team.</summary>
public sealed class OwnDomainNameTests
{
    [Theory]
    [InlineData("kurguocakbasi.com", "kurguocakbasi.com")]
    [InlineData("  KURGUOCAKBASI.COM. ", "kurguocakbasi.com")]
    [InlineData("https://www.kurguocakbasi.com.tr/menu?x=1", "kurguocakbasi.com.tr")]
    [InlineData("kurguocakbasi.com#adres", "kurguocakbasi.com")]
    [InlineData("SİPARİS.kurgu-ocakbasi.com", "siparis.kurgu-ocakbasi.com")]
    [InlineData("7kurgu.com", "7kurgu.com")]
    public void ANameIsRead_HoweverItWasTyped(string typed, string ascii)
    {
        var name = OwnDomainName.Read(typed);
        Assert.NotNull(name);
        Assert.Equal((ascii, ascii), (name.Ascii, name.Text));
    }

    [Theory]
    [InlineData("kurguocakbaşı.com")]
    [InlineData("çiğköfteci.com.tr")]
    public void TurkishLetters_AreRegisteredAsTheirAsciiForm_AndReadAsTyped(string typed)
    {
        var name = OwnDomainName.Read(typed)!;
        Assert.StartsWith("xn--", name.Ascii, StringComparison.Ordinal);
        Assert.Equal(typed, name.Text);
        Assert.Equal(name.Ascii, OwnDomainName.Read(name.Ascii)!.Ascii);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("kurguocakbasi")]
    [InlineData("kurgu ocakbasi.com")]
    [InlineData("info@kurguocakbasi.com")]
    [InlineData("kurgu_ocakbasi.com")]
    [InlineData("-kurgu.com")]
    [InlineData("kurgu-.com")]
    [InlineData("kurgu..com")]
    [InlineData(".com")]
    [InlineData("kurgu.c")]
    [InlineData("192.0.2.1")]
    [InlineData("kurgu.com:8080")]
    [InlineData("http://")]
    [InlineData("kurgu.com\r\nexample.com")]
    public void AnythingElse_IsNoName(string? typed) => Assert.Null(OwnDomainName.Read(typed));

    [Fact]
    public void ANameThatIsTooLong_IsNoName()
    {
        Assert.Null(OwnDomainName.Read(new string('a', 64) + ".com"));
        Assert.Null(OwnDomainName.Read(string.Join('.', Enumerable.Repeat(new string('a', 60), 5)) + ".com"));
        Assert.NotNull(OwnDomainName.Read(new string('a', 63) + ".com"));
    }
}
