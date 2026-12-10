using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ServiceGroupingTests
{
    [Fact]
    public void Docker_targets_get_their_own_section_even_when_grouped_as_infrastructure()
    {
        var services = new[]
        {
            new ServiceDefinition { Id = "keycloak", Kind = ServiceKind.Docker, Group = "infrastructure" },
            new ServiceDefinition { Id = "redis", Kind = ServiceKind.Endpoint, Group = "infrastructure" }
        };

        var groups = ServiceGrouping.Group(services);

        Assert.Equal(new[] { "docker", "infrastructure" }, groups.Select(group => group.Key));
        Assert.Equal("Docker", groups[0].DisplayName);
        Assert.Single(groups[0].Services);
    }

    [Fact]
    public void Sections_follow_the_preferred_order()
    {
        var services = new[]
        {
            new ServiceDefinition { Id = "suite", Group = "frontend" },
            new ServiceDefinition { Id = "workers", Group = "workers" },
            new ServiceDefinition { Id = "iam", Group = "backend" },
            new ServiceDefinition { Id = "keycloak", Kind = ServiceKind.Docker },
            new ServiceDefinition { Id = "redis", Kind = ServiceKind.Endpoint, Group = "infrastructure" }
        };

        var groups = ServiceGrouping.Group(services);

        Assert.Equal(
            new[] { "docker", "backend", "frontend", "infrastructure", "workers" },
            groups.Select(group => group.Key));
        Assert.Equal("Workers", groups[^1].DisplayName);
    }

    [Fact]
    public void Services_without_a_group_land_in_other()
    {
        var groups = ServiceGrouping.Group(new[] { new ServiceDefinition { Id = "misc" } });

        var group = Assert.Single(groups);
        Assert.Equal("other", group.Key);
        Assert.Equal("Other", group.DisplayName);
    }

    [Fact]
    public void Order_within_a_section_is_preserved()
    {
        var services = new[]
        {
            new ServiceDefinition { Id = "iam", Group = "backend" },
            new ServiceDefinition { Id = "core", Group = "backend" },
            new ServiceDefinition { Id = "pms", Group = "backend" }
        };

        var group = Assert.Single(ServiceGrouping.Group(services));

        Assert.Equal(new[] { "iam", "core", "pms" }, group.Services.Select(service => service.Id));
    }

    [Fact]
    public void The_example_catalog_produces_the_expected_sections()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "services.example.json");
        var result = Core.Configuration.ConfigLoader.LoadFromFile(path);
        Assert.True(result.IsValid);

        var groups = ServiceGrouping.Group(result.Config!.Services);

        Assert.Equal(
            new[] { "docker", "backend", "frontend", "infrastructure" },
            groups.Select(group => group.Key));

        Assert.Single(groups[0].Services);
        Assert.Equal(7, groups[1].Services.Count);
        Assert.Equal(4, groups[2].Services.Count);
        Assert.Single(groups[3].Services);
    }
}
