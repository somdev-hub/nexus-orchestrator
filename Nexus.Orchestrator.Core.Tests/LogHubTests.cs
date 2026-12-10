using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class LogHubTests
{
    [Fact]
    public void Ring_buffer_evicts_the_oldest_line()
    {
        var buffer = new LogRingBuffer(2);
        buffer.Add(Line("one"));
        buffer.Add(Line("two"));
        buffer.Add(Line("three"));

        Assert.Equal(2, buffer.Count);
        Assert.Equal(new[] { "two", "three" }, buffer.Snapshot().Select(line => line.Text));
        Assert.Equal(1, buffer.DroppedCount);
    }

    [Fact]
    public async Task Buffers_batches_and_persists_logs_to_disk()
    {
        using var temp = new TempDirectory();
        await using var hub = new LogHub(
            temp.Path,
            perServiceCapacity: 10,
            flushInterval: TimeSpan.FromMilliseconds(20));

        var received = new List<LogLine>();
        var gate = new object();
        hub.BatchReady += (_, e) =>
        {
            lock (gate)
            {
                received.AddRange(e.Lines);
            }
        };

        hub.Write(Line("iam", "one"));
        hub.Write(Line("iam", "two"));
        hub.Write(Line("iam", "three", LogStream.StandardError));

        var gotAll = await WaitUntilAsync(
            () =>
            {
                lock (gate)
                {
                    return received.Count >= 3;
                }
            },
            TimeSpan.FromSeconds(5));

        Assert.True(gotAll, "Expected a batch containing all three lines.");
        Assert.Equal(3, hub.GetSnapshot("iam").Count);
        Assert.Equal(3, hub.GetMergedSnapshot().Count);

        await hub.CompleteAsync();

        var files = Directory.GetFiles(temp.Path, "*.log");
        var file = Assert.Single(files);
        var content = await File.ReadAllTextAsync(file);

        Assert.Contains("one", content);
        Assert.Contains("two", content);
        Assert.Contains("[ERR] three", content);
    }

    [Fact]
    public async Task Sanitizes_service_ids_in_file_names()
    {
        using var temp = new TempDirectory();
        await using var hub = new LogHub(temp.Path, flushInterval: TimeSpan.FromMilliseconds(10));

        hub.Write(Line("api/v1:processor", "hello"));
        await hub.CompleteAsync();

        var file = Assert.Single(Directory.GetFiles(temp.Path, "*.log"));
        var name = Path.GetFileName(file);
        Assert.StartsWith("api_v1_processor-", name, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Merged_snapshot_is_ordered_and_capped()
    {
        using var temp = new TempDirectory();
        await using var hub = new LogHub(temp.Path, flushInterval: TimeSpan.FromMilliseconds(10));

        var now = DateTimeOffset.UtcNow;
        hub.Write(new LogLine("b", now.AddSeconds(2), LogStream.StandardOutput, "late"));
        hub.Write(new LogLine("a", now.AddSeconds(1), LogStream.StandardOutput, "early"));

        var merged = await WaitUntilAsync(
            () => hub.GetMergedSnapshot().Count == 2,
            TimeSpan.FromSeconds(5))
            ? hub.GetMergedSnapshot(1)
            : Array.Empty<LogLine>();

        var line = Assert.Single(merged);
        Assert.Equal("late", line.Text);

        await hub.CompleteAsync();
    }

    [Fact]
    public async Task Attaches_to_a_process_manager()
    {
        using var temp = new TempDirectory();
        var manager = new ProcessManager();
        var hub = new LogHub(temp.Path, flushInterval: TimeSpan.FromMilliseconds(20));
        hub.Attach(manager);

        try
        {
            var service = new ServiceDefinition
            {
                Id = "echo",
                Name = "Echo",
                Command = "cmd",
                Args = new List<string> { "/d", "/s", "/c", "echo hello-from-process" }
            };

            var result = manager.Start(service);
            Assert.True(result.Success, result.Error);

            var captured = await WaitUntilAsync(
                () => hub.GetSnapshot("echo").Any(line => line.Text.Contains("hello-from-process", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(10));

            Assert.True(captured, "Expected the process output to reach the log hub.");
        }
        finally
        {
            await manager.DisposeAsync();
            await hub.DisposeAsync();
        }

        var file = Assert.Single(Directory.GetFiles(temp.Path, "*.log"));
        Assert.Contains("hello-from-process", await File.ReadAllTextAsync(file));
    }

    private static LogLine Line(string text, LogStream stream = LogStream.StandardOutput) =>
        new("svc", DateTimeOffset.UtcNow, stream, text);

    private static LogLine Line(string serviceId, string text, LogStream stream = LogStream.StandardOutput) =>
        new(serviceId, DateTimeOffset.UtcNow, stream, text);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return condition();
    }
}
