using Nexus.Orchestrator.Core.Domain;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ServiceStateMapperTests
{
    [Theory]
    [InlineData(ServiceStatus.Stopped, ServicePhase.Stopped)]
    [InlineData(ServiceStatus.Starting, ServicePhase.Starting)]
    [InlineData(ServiceStatus.Running, ServicePhase.Running)]
    [InlineData(ServiceStatus.Stopping, ServicePhase.Stopping)]
    [InlineData(ServiceStatus.Failed, ServicePhase.Failed)]
    public void Engine_statuses_map_onto_display_phases(ServiceStatus status, ServicePhase expected)
    {
        var state = Map(status);

        Assert.Equal(expected, state.Phase);
        Assert.Equal("core", state.ServiceId);
    }

    [Fact]
    public void An_unhealthy_engine_status_stays_in_the_running_phase()
    {
        var state = Map(ServiceStatus.Unhealthy, healthy: false);

        Assert.Equal(ServicePhase.Running, state.Phase);
        Assert.Equal(HealthState.Unhealthy, state.Health);
        Assert.True(state.NeedsAttention);
        Assert.True(state.IsActive);
        Assert.Equal("unhealthy", state.ShortLabel);
    }

    [Fact]
    public void A_running_healthy_service_reports_a_healthy_state()
    {
        var state = Map(ServiceStatus.Running, healthy: true);

        Assert.Equal(HealthState.Healthy, state.Health);
        Assert.False(state.NeedsAttention);
        Assert.Equal("running", state.ShortLabel);
    }

    [Fact]
    public void A_failed_service_needs_attention_and_shows_its_exit_code()
    {
        var state = ServiceStateMapper.Exited(Definition("core"), 3, "boot failed");

        Assert.Equal(ServicePhase.Exited, state.Phase);
        Assert.Equal(3, state.ExitCode);
        Assert.Equal("exit 3", state.ShortLabel);
        Assert.True(state.NeedsAttention);
        Assert.Equal("boot failed", state.Message);
    }

    [Fact]
    public void A_clean_exit_is_not_treated_as_a_failure()
    {
        var state = ServiceStateMapper.Exited(Definition("core"), 0);

        Assert.Equal(ServicePhase.Stopped, state.Phase);
        Assert.False(state.NeedsAttention);
    }

    [Fact]
    public void Waiting_on_a_dependency_is_informational_not_an_error()
    {
        var state = ServiceStateMapper.WaitingOn(Definition("pms", "PMS"), "iam");

        Assert.Equal(ServicePhase.WaitingOnDependency, state.Phase);
        Assert.Equal("iam", state.WaitingOnServiceId);
        Assert.Equal("waiting on iam", state.ShortLabel);
        Assert.True(state.IsBlocked);
        Assert.False(state.NeedsAttention);
        Assert.Contains("PMS", state.Message);
    }

    [Fact]
    public void A_waiting_state_without_a_dependency_still_reads_sensibly()
    {
        var state = new ServiceState("pms", ServicePhase.WaitingOnDependency);

        Assert.Equal("waiting on a dependency", state.ShortLabel);
    }

    [Fact]
    public void The_last_error_wins_over_the_health_message()
    {
        var state = Map(ServiceStatus.Failed, healthMessage: "port 8080 busy", lastError: "exit 1");

        Assert.Equal("exit 1", state.Message);
    }

    private static ServiceState Map(
        ServiceStatus status,
        bool healthy = false,
        string? healthMessage = null,
        string? lastError = null) =>
        ServiceStateMapper.FromSnapshot(
            Definition("core"),
            new ServiceSnapshot(
                "core",
                status,
                ProcessId: 42,
                PortOwnerProcessId: null,
                IsExternallyManaged: false,
                IsHealthy: healthy,
                HealthMessage: healthMessage,
                LastError: lastError,
                StartedAt: DateTimeOffset.UnixEpoch,
                RestartAttempts: 0,
                ProcessTreeCount: 1));

    private static ServiceDefinition Definition(string id, string? name = null) =>
        new() { Id = id, Name = name ?? id };
}
