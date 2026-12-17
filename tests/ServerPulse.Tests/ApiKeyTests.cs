using Microsoft.AspNetCore.Mvc.Testing;

namespace ServerPulse.Tests;

public sealed class ApiKeyTests
{
    [Theory]
    [InlineData("short")]
    [InlineData("123456789012345")]
    public void HubRejectsKeysShorterThanSixteenCharacters(string key)
    {
        using var factory = new HubFactory(key);
        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("at least 16", exception.ToString());
    }
}
