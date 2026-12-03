using RudhraLekha.Domain;

namespace RudhraLekha.Domain.Tests;

public sealed class AppVersionTests
{
    [Fact]
    public void The_version_is_major_minor_build_from_the_VERSION_file()
    {
        var repo = AppContext.BaseDirectory;
        while (repo is not null && !File.Exists(Path.Combine(repo, "VERSION")))
        {
            repo = Path.GetDirectoryName(repo);
        }

        var majorMinor = File.ReadAllText(Path.Combine(repo!, "VERSION")).Trim();
        Assert.Matches(@"^\d+\.\d+$", majorMinor);
        Assert.Matches($@"^{System.Text.RegularExpressions.Regex.Escape(majorMinor)}\.\d+$", AppVersion.Current);
    }
}
