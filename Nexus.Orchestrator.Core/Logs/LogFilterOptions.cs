namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Predicate for the log surface: visible services (the rail's eye toggles), minimum
/// severity and free-text search. Toggling an eye only changes this predicate; the
/// buffers are never rebuilt.
/// </summary>
public sealed record LogFilterOptions
{
    /// <summary>
    /// Service ids whose lines pass. <c>null</c> means "every service". Callers must use a
    /// case-insensitive set (<see cref="StringComparer.OrdinalIgnoreCase"/>).
    /// </summary>
    public IReadOnlySet<string>? VisibleServices { get; init; }

    public LogSeverity MinimumSeverity { get; init; } = LogSeverity.Unknown;

    public string? SearchText { get; init; }

    public static LogFilterOptions All { get; } = new();

    public bool IsActive =>
        VisibleServices is not null ||
        MinimumSeverity > LogSeverity.Unknown ||
        !string.IsNullOrWhiteSpace(SearchText);

    public bool Matches(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (VisibleServices is not null && !VisibleServices.Contains(line.ServiceId))
        {
            return false;
        }

        if (line.EffectiveSeverity < MinimumSeverity)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var search = SearchText.AsSpan().Trim();

            if (search.IsEmpty)
            {
                return true;
            }

            return line.Text.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                   line.ServiceId.AsSpan().Contains(search, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }
}
