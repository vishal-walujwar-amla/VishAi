using ReportScheduler.Services.AzureStorage;
using Xunit;

namespace ReportScheduler.Tests;

public class AzureStorageZipTests
{
    [Theory]
    [InlineData("a/b.bak", "a/b.bak")]
    [InlineData("../../etc/passwd", "etc/passwd")]
    [InlineData("/rooted/x", "rooted/x")]
    [InlineData("C:/win/x", "C/win/x")]
    [InlineData("./a/./b", "a/b")]
    [InlineData("..", "file")]
    public void Zip_entries_cannot_climb_out(string name, string expected) => Assert.Equal(expected, AzsLogic.SafeZipPath(name));

    [Fact]
    public void Backslashes_are_treated_as_separators() => Assert.Equal("a/b", AzsLogic.SafeZipPath("..\u005c..\u005ca\u005cb"));
}
