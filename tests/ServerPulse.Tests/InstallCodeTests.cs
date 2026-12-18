using ServerPulse.Hub;

namespace ServerPulse.Tests;

public class InstallCodeTests
{
    [Fact]
    public void ACodeRoundTripsItsValues()
    {
        var code = InstallCode.Create("https://hub-pc:7043", "a-key-with-+/=-chars-123", new string('a', 64));

        var parsed = InstallCode.Parse(code);

        Assert.StartsWith("SP1.", code);
        Assert.DoesNotContain('=', code);
        Assert.DoesNotContain('+', code);
        Assert.DoesNotContain('/', code);
        Assert.Equal(new InstallCode.Payload("https://hub-pc:7043", "a-key-with-+/=-chars-123", new string('a', 64)), parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SP2.abc")]
    [InlineData("SP1.!!!")]
    [InlineData("SP1.e30")]
    public void DamagedCodesAreRejectedOrIncomplete(string code)
    {
        var parsed = InstallCode.Parse(code);

        Assert.True(parsed is null || parsed.Url is null);
    }
}
