using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class LogFileWriterTests
{
    [Fact]
    public void Rolls_over_to_a_new_file_at_midnight()
    {
        using var temp = new TempDirectory();
        using var writer = new LogFileWriter(temp.Path);

        var yesterday = DateTimeOffset.Now.AddDays(-1);
        var today = DateTimeOffset.Now;

        writer.Write(new LogLine("iam", yesterday, LogStream.StandardOutput, "old"));
        writer.Write(new LogLine("iam", today, LogStream.StandardOutput, "new"));
        writer.Dispose();

        var files = Directory.GetFiles(temp.Path, "*.log")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(2, files.Length);
        Assert.EndsWith($"{yesterday.LocalDateTime:yyyyMMdd}.log", files[0], StringComparison.Ordinal);
        Assert.EndsWith($"{today.LocalDateTime:yyyyMMdd}.log", files[1], StringComparison.Ordinal);
        Assert.Contains("old", File.ReadAllText(files[0]));
        Assert.Contains("new", File.ReadAllText(files[1]));
    }
}
