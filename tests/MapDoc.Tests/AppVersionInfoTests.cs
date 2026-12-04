using System.Text.RegularExpressions;
using MapDoc.Core;

namespace MapDoc.Tests;

public class AppVersionInfoTests
{
    [Theory]
    [InlineData("0.6.0", "0.6.0")]
    [InlineData("0.6.0+a1b2c3d", "0.6.0")]
    [InlineData("0.6.0-preview.2+deadbeef", "0.6.0-preview.2")]
    [InlineData("v1.2.0", "1.2.0")]
    [InlineData("V1.2.0+meta", "1.2.0")]
    [InlineData("", "0.0.0")]
    [InlineData("   ", "0.0.0")]
    [InlineData(null, "0.0.0")]
    public void ParseDisplayVersion_NormalizesExpectedFormats(string? raw, string expected)
    {
        Assert.Equal(expected, AppVersionInfo.ParseDisplayVersion(raw));
    }

    [Fact]
    public void GetDisplayVersion_ReadsCoreAssemblySemver()
    {
        var assembly = typeof(AppVersionInfo).Assembly;
        var display = AppVersionInfo.GetDisplayVersion(assembly);
        var full = AppVersionInfo.GetFullVersion(assembly);

        Assert.Matches(@"^\d+\.\d+\.\d+", display);
        Assert.False(string.IsNullOrWhiteSpace(full));
        Assert.StartsWith(display, full, StringComparison.Ordinal);
    }
}
