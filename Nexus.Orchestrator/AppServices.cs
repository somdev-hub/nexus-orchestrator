using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Logging;
using Nexus.Orchestrator.Core.Services;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator;

/// <summary>
/// Composition root for the desktop app. Built once at startup, disposed implicitly with the
/// process. Long-lived services (settings, color allocator, logging) are singletons; view
/// models are transient so a re-created page does not share stale state.
/// </summary>
internal static class AppServices
{
    /// <summary>Folder for every per-user artifact: settings, app logs, captured service logs.</summary>
    public static string LocalDataRoot
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = AppContext.BaseDirectory;
            }

            return Path.Combine(localAppData, "NexusOrchestrator");
        }
    }

    public static IServiceProvider Build()
    {
        var settingsPath = Path.Combine(LocalDataRoot, "settings.json");
        var appLogDirectory = Path.Combine(LocalDataRoot, "app-logs");

        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new FileLoggerProvider(appLogDirectory));
        });

        services.AddSingleton(serviceProvider =>
            new JsonSettingsStore(
                settingsPath,
                serviceProvider.GetRequiredService<ILogger<JsonSettingsStore>>()));

        services.AddSingleton<ISettingsStore>(serviceProvider =>
            serviceProvider.GetRequiredService<JsonSettingsStore>());

        services.AddSingleton<IServiceColorMapStore>(serviceProvider =>
            serviceProvider.GetRequiredService<JsonSettingsStore>());

        services.AddSingleton<ServiceColorAllocator>();

        // One engine client for the whole app: the supervisor subscribes to its event stream and
        // reuses the connection; it is never disposed by the supervisor.
        services.AddSingleton<IDockerEngineClient>(serviceProvider =>
            new DockerEngineClient(
                client: null,
                serviceProvider.GetRequiredService<ILogger<DockerEngineClient>>()));

        services.AddTransient(serviceProvider => new MainViewModel(
            DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("The main view model must be created on the UI thread."),
            serviceProvider.GetRequiredService<ISettingsStore>(),
            serviceProvider.GetRequiredService<ServiceColorAllocator>(),
            serviceProvider.GetRequiredService<ILogger<MainViewModel>>(),
            serviceProvider.GetRequiredService<IDockerEngineClient>()));

        return services.BuildServiceProvider();
    }
}
