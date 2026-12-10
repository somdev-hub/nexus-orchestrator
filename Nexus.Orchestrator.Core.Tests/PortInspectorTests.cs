using System.Net;
using System.Net.Sockets;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class PortInspectorTests
{
    [Fact]
    public void Finds_the_pid_listening_on_a_port()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var pid = PortInspector.GetListeningProcessId(port);

            Assert.Equal(Environment.ProcessId, pid);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Returns_null_for_a_port_that_is_not_listening()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        Assert.Null(PortInspector.GetListeningProcessId(port));
    }

    [Fact]
    public void Lists_listeners_as_port_to_pid()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var listeners = PortInspector.GetListeners();

            Assert.Equal(Environment.ProcessId, listeners[port]);
        }
        finally
        {
            listener.Stop();
        }
    }
}
