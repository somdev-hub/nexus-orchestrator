using Nexus.Orchestrator.Core.Configuration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class RepoRootLocatorTests
{
    [Fact]
    public void Finds_the_root_from_a_nested_directory()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("nexus/iam");
        temp.CreateDirectory("nexus-ui/hr");
        var nested = temp.CreateDirectory("nexus-orchestrator/Nexus.Orchestrator/bin/x64/Debug");

        var root = RepoRootLocator.Find(nested);

        Assert.Equal(Path.GetFullPath(temp.Path), root, ignoreCase: true);
    }

    [Fact]
    public void Returns_null_when_the_markers_are_missing()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("some/nested/folder");

        Assert.Null(RepoRootLocator.Find(Path.Combine(temp.Path, "some")));
    }

    [Fact]
    public void Matches_only_directories_that_contain_services()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("nexus");
        temp.CreateDirectory("nexus-ui");

        Assert.True(RepoRootLocator.MatchesConfig(temp.Path));
        Assert.False(RepoRootLocator.MatchesConfig(Path.Combine(temp.Path, "nexus")));
        Assert.False(RepoRootLocator.MatchesConfig(null));
    }
}
