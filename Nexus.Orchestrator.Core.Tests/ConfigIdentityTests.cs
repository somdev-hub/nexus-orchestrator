using Nexus.Orchestrator.Core.Configuration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ConfigIdentityTests
{
    [Theory]
    [InlineData("Project Nexus", "project-nexus")]
    [InlineData("  @Nexus/UI  ", "nexus-ui")]
    [InlineData("HR_Backend", "hr-backend")]
    [InlineData("a---b", "a-b")]
    public void Slugify_produces_url_friendly_ids(string value, string expected)
    {
        Assert.Equal(expected, ConfigIdentity.Slugify(value));
    }

    [Fact]
    public void Slugify_falls_back_for_empty_names()
    {
        Assert.Equal("workspace", ConfigIdentity.Slugify("!!!", "workspace"));
        Assert.Equal("service", ConfigIdentity.Slugify(null));
    }

    [Fact]
    public void UniqueId_appends_a_numeric_suffix()
    {
        var existing = new[] { "iam", "core", "iam-2" };

        Assert.Equal("iam-3", ConfigIdentity.UniqueId("iam", existing));
        Assert.Equal("pms", ConfigIdentity.UniqueId("pms", existing));
    }
}
