using Wasla.Application.Tours;

namespace Wasla.UnitTests.Tours;

public sealed class ProductTourKeysTests
{
    [Theory]
    [InlineData("live-screen-intro:v1", true)]
    [InlineData("live-screen-intro:v2", true)]
    [InlineData("live-screen-intro", false)]
    [InlineData("../secret", false)]
    [InlineData(null, false)]
    public void OnlyAVersionedKey_IsStorable(string? key, bool storable) =>
        Assert.Equal(storable, ProductTourKeys.IsStorable(key));
}
