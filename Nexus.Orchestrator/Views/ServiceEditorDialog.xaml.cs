using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nexus.Orchestrator.Core.Configuration;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Views;

/// <summary>
/// Adds a service to the active workspace, or edits an existing one. The folder is inspected
/// for known project files to prefill the type and commands; nothing is locked.
/// </summary>
public sealed partial class ServiceEditorDialog : ContentDialog
{
    private readonly string _workspaceRoot;
    private readonly ServiceDefinition? _existing;

    public ServiceEditorDialog(string workspaceRoot)
        : this(null, workspaceRoot)
    {
    }

    public ServiceEditorDialog(ServiceDefinition? existing, string workspaceRoot)
    {
        InitializeComponent();

        _existing = existing;
        _workspaceRoot = workspaceRoot;

        if (existing is null)
        {
            Title = "Add service";
            PrimaryButtonText = "Add service";
            RootBox.Text = workspaceRoot;
            TypeBox.SelectedIndex = 0;
            DetectionText.Text = "Choose a folder to detect the service type, or fill the fields manually.";
        }
        else
        {
            Title = $"Edit {existing.Name}";
            PrimaryButtonText = "Save";
            RootBox.Text = existing.ResolvedWorkingDirectory ?? workspaceRoot;
            NameBox.Text = existing.Name;
            TypeBox.SelectedIndex = TypeIndex(existing);
            CommandBox.Text = existing.Command ?? string.Empty;
            ArgsBox.Text = WindowsArgumentEscaper.Join(existing.Args);
            StopCommandBox.Text = existing.StopCommand ?? string.Empty;
            StopArgsBox.Text = WindowsArgumentEscaper.Join(existing.StopArgs);
            PortBox.Text = existing.Ports.Count > 0 ? existing.Ports[0].ToString() : string.Empty;
            HealthBox.Text = existing.Health?.Type == HealthCheckType.Http
                ? existing.Health.Url ?? string.Empty
                : string.Empty;
            DetectionText.Text = "Editing an existing service. Use Detect to refill the fields from the project files.";
        }
    }

    /// <summary>Filled on a successful primary click, otherwise null.</summary>
    public ServiceDefinition? Result { get; private set; }

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var folder = await FolderPickerHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        RootBox.Text = folder;
        ApplyDetection(ServiceDetector.Detect(folder));
    }

    private void OnDetectClick(object sender, RoutedEventArgs e) =>
        ApplyDetection(ServiceDetector.Detect(RootBox.Text.Trim()));

    private void ApplyDetection(ServiceDetection? detection)
    {
        var root = RootBox.Text.Trim();

        if (detection is null)
        {
            DetectionText.Text = Directory.Exists(root)
                ? "No pom.xml, package.json, or Docker Compose file found. Pick the type and fill the commands manually."
                : "Choose an existing folder.";
            return;
        }

        DetectionText.Text = $"Detected {Describe(detection.Type)} from {detection.Evidence}.";
        NameBox.Text = detection.SuggestedName;
        TypeBox.SelectedIndex = detection.Type switch
        {
            DetectedServiceType.Backend => 0,
            DetectedServiceType.Frontend => 1,
            _ => 2
        };
        CommandBox.Text = detection.StartCommand;
        ArgsBox.Text = WindowsArgumentEscaper.Join(detection.StartArgs);
        StopCommandBox.Text = detection.StopCommand ?? string.Empty;
        StopArgsBox.Text = WindowsArgumentEscaper.Join(detection.StopArgs);
        PortBox.Text = detection.Port?.ToString() ?? string.Empty;
        HealthBox.Text = detection.HealthUrl ?? string.Empty;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var issues = new List<string>();
        var root = RootBox.Text.Trim();
        var name = NameBox.Text.Trim();
        var command = CommandBox.Text.Trim();
        var healthUrl = HealthBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(root))
        {
            issues.Add("Choose the service root folder.");
        }
        else if (!Directory.Exists(root))
        {
            issues.Add($"The folder does not exist: {root}");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            issues.Add("Enter a service name.");
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            issues.Add("Enter the start command.");
        }

        int? port = null;
        if (!string.IsNullOrWhiteSpace(PortBox.Text))
        {
            if (int.TryParse(PortBox.Text.Trim(), out var parsed) && parsed is >= 1 and <= 65535)
            {
                port = parsed;
            }
            else
            {
                issues.Add("Port must be a number between 1 and 65535.");
            }
        }

        if (healthUrl.Length > 0 &&
            (!Uri.TryCreate(healthUrl, UriKind.Absolute, out var healthUri) ||
             (healthUri.Scheme != Uri.UriSchemeHttp && healthUri.Scheme != Uri.UriSchemeHttps)))
        {
            issues.Add("Health URL must be an absolute http(s) URL.");
        }

        if (issues.Count > 0)
        {
            ErrorBar.Message = string.Join(Environment.NewLine, issues);
            ErrorBar.IsOpen = true;
            args.Cancel = true;
            return;
        }

        ErrorBar.IsOpen = false;
        Result = BuildDefinition(root, name, command, port, healthUrl);
    }

    private ServiceDefinition BuildDefinition(
        string root,
        string name,
        string command,
        int? port,
        string healthUrl)
    {
        var type = TypeBox.SelectedIndex switch
        {
            1 => DetectedServiceType.Frontend,
            2 => DetectedServiceType.Docker,
            _ => DetectedServiceType.Backend
        };

        var ports = new List<int>();
        if (port is int value)
        {
            ports = _existing is not null && _existing.Ports.Contains(value)
                ? _existing.Ports.ToList()
                : new List<int> { value };
        }

        HealthDefinition? health = null;
        if (healthUrl.Length > 0)
        {
            health = new HealthDefinition
            {
                Type = HealthCheckType.Http,
                Url = healthUrl,
                ExpectStatus = _existing?.Health?.ExpectStatus ?? 200,
                BodyContains = _existing?.Health?.BodyContains,
                TimeoutSeconds = _existing?.Health?.TimeoutSeconds ?? 5
            };
        }

        return new ServiceDefinition
        {
            Id = _existing?.Id ?? ConfigIdentity.Slugify(name),
            Name = name,
            Group = type switch
            {
                DetectedServiceType.Frontend => "frontend",
                DetectedServiceType.Docker => "infrastructure",
                _ => "backend"
            },
            Kind = type == DetectedServiceType.Docker ? ServiceKind.Docker : ServiceKind.Process,
            Command = command,
            Args = WindowsArgumentEscaper.Split(ArgsBox.Text).ToList(),
            StopCommand = NullIfEmpty(StopCommandBox.Text),
            StopArgs = WindowsArgumentEscaper.Split(StopArgsBox.Text).ToList(),
            WorkingDirectory = BuildWorkingDirectory(root),
            Ports = ports,
            Health = health,
            AutoStart = _existing?.AutoStart ?? true,
            StartTimeoutSeconds = _existing?.StartTimeoutSeconds ?? DefaultStartTimeout(type),
            StopTimeoutSeconds = _existing?.StopTimeoutSeconds ?? 15,
            StartupLogPattern = _existing?.StartupLogPattern,
            DependsOn = _existing?.DependsOn.ToList() ?? new List<string>(),
            Restart = _existing?.Restart ?? new RestartOptions(),
            OpenUrl = _existing?.OpenUrl,
            RunMode = _existing?.RunMode,
            EnvFile = _existing?.EnvFile,
            Env = _existing is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(_existing.Env, StringComparer.OrdinalIgnoreCase)
        };
    }

    private string BuildWorkingDirectory(string root)
    {
        var fullPath = Path.GetFullPath(root);

        if (!string.IsNullOrWhiteSpace(_workspaceRoot) && Directory.Exists(_workspaceRoot))
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(_workspaceRoot), fullPath);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                return relative == "."
                    ? "{repoRoot}"
                    : "{repoRoot}/" + relative.Replace('\\', '/');
            }
        }

        return fullPath;
    }

    private static int TypeIndex(ServiceDefinition definition) =>
        definition.Kind == ServiceKind.Docker
            ? 2
            : string.Equals(definition.Group, "frontend", StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;

    private static int DefaultStartTimeout(DetectedServiceType type) =>
        type == DetectedServiceType.Backend ? 240 : 300;

    private static string? NullIfEmpty(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Describe(DetectedServiceType type) => type switch
    {
        DetectedServiceType.Backend => "a backend project",
        DetectedServiceType.Frontend => "a frontend project",
        _ => "a Docker Compose project"
    };
}
