using AgentOS.Cli;

namespace AgentOS.Cli.Tests;

public class ReleasePackagingTests
{
    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    public async Task VersionFlagPrintsNonEmptyVersionAndExitsZero(string flag)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exitCode = await AgentOS.Cli.Cli.RunAsync([flag], stdout, stderr);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr.ToString());
        Assert.False(string.IsNullOrWhiteSpace(stdout.ToString()));
    }
}
