using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Configuration;

/// <summary>
/// Finds the repository root by walking up from a start directory until it finds
/// both the `nexus` backend folder and the `nexus-ui` frontend folder.
/// This keeps the unpackaged app working when it runs from a bin folder that is
/// several levels below the repository.
/// </summary>
public static class RepoRootLocator
{
    public static string? Find(string startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(startDirectory));

            while (current is not null)
            {
                if (LooksLikeRepository(current.FullName))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        return null;
    }

    public static bool LooksLikeRepository(string directory) =>
        Directory.Exists(Path.Combine(directory, "nexus")) &&
        Directory.Exists(Path.Combine(directory, "nexus-ui"));

    /// <summary>
    /// True when the config's resolved repo root actually contains the services,
    /// used to detect a `..` that pointed at a bin folder instead of the repository.
    /// </summary>
    public static bool MatchesConfig(string? resolvedRepoRoot) =>
        !string.IsNullOrWhiteSpace(resolvedRepoRoot) &&
        LooksLikeRepository(resolvedRepoRoot);

    public static bool HasNexusFolder(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        Directory.Exists(Path.Combine(directory, "nexus"));
}
