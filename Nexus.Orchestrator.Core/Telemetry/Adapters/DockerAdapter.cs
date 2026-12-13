using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Telemetry.Adapters;

/// <summary>
/// Tier 1 for containers. <c>docker stats --no-stream</c> is slow (1-3 s), so the poller runs it
/// serially and the default interval for docker targets is 10 s.
/// </summary>
public sealed class DockerAdapter : ITelemetryAdapter
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public TelemetryKind Kind => TelemetryKind.Docker;

    public async Task<MetricSnapshot?> CollectAsync(
        ServiceDefinition definition,
        TelemetryContext context,
        CancellationToken cancellationToken)
    {
        var resolved = TelemetryResolver.Resolve(definition);
        if (resolved.Kind != TelemetryKind.Docker || string.IsNullOrWhiteSpace(resolved.Container))
        {
            return null;
        }

        var (exitCode, stdout, _) = await RunAsync(
            new[] { "stats", "--no-stream", "--format", "{{json .}}", resolved.Container! },
            cancellationToken).ConfigureAwait(false);

        if (exitCode is null)
        {
            // Docker CLI is not installed or timed out; let the poller back off.
            return null;
        }

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return MetricSnapshot.Empty(definition.Id, TelemetryKind.Docker, DateTimeOffset.UtcNow) with
            {
                Health = context.Health,
                LastError = $"Docker container '{resolved.Container}' is not available."
            };
        }

        try
        {
            using var document = JsonDocument.Parse(stdout.Trim());
            var root = document.RootElement;

            return new MetricSnapshot(
                definition.Id,
                DateTimeOffset.UtcNow,
                TelemetryKind.Docker,
                context.Health,
                Array.Empty<HealthComponent>(),
                ParsePercent(ReadString(root, "CPUPerc")),
                ParseMemory(ReadString(root, "MemUsage")),
                null,
                ParsePids(ReadString(root, "PIDs")),
                null,
                context.RunningSince is { } since
                    ? DateTimeOffset.UtcNow - since
                    : null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? ParsePercent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim().TrimEnd('%');
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>Parses "412.3MiB / 7.66GiB" and returns the used side in bytes.</summary>
    private static long? ParseMemory(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var slash = text.IndexOf('/');
        var used = (slash >= 0 ? text[..slash] : text).Trim();

        var unitStart = 0;
        while (unitStart < used.Length &&
               (char.IsDigit(used[unitStart]) || used[unitStart] is '.' or ','))
        {
            unitStart++;
        }

        var numberText = used[..unitStart].Replace(',', '.');
        var unit = used[unitStart..].Trim();

        if (!double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var multiplier = unit switch
        {
            "B" => 1d,
            "KiB" => 1024d,
            "MiB" => 1024d * 1024d,
            "GiB" => 1024d * 1024d * 1024d,
            "TiB" => 1024d * 1024d * 1024d * 1024d,
            "kB" => 1000d,
            "MB" => 1000d * 1000d,
            "GB" => 1000d * 1000d * 1000d,
            "TB" => 1000d * 1000d * 1000d * 1000d,
            _ => 1d
        };

        return (long)Math.Round(number * multiplier);
    }

    private static int? ParsePids(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static async Task<(int? ExitCode, string Output, string Error)> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, string.Empty, string.Empty);
        }

        if (process is null)
        {
            return (null, string.Empty, string.Empty);
        }

        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(Timeout);

            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

                return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                return (null, string.Empty, string.Empty);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return (null, string.Empty, string.Empty);
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Best effort.
        }
    }
}
