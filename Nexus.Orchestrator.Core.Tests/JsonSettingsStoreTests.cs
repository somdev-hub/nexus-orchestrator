using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class JsonSettingsStoreTests
{
    [Fact]
    public void Missing_file_yields_defaults()
    {
        using var temp = new TempDirectory();
        var store = new JsonSettingsStore(System.IO.Path.Combine(temp.Path, "settings.json"));

        Assert.False(store.Current.NormalizeCpu);
        Assert.Empty(store.Current.ServiceColorSlots);
        Assert.Equal(OrchestratorSettings.DefaultWindowWidth, store.Current.WindowWidth);
        Assert.EndsWith("settings.json", store.Location, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Values_round_trip_through_the_file()
    {
        using var temp = new TempDirectory();
        var path = System.IO.Path.Combine(temp.Path, "settings.json");

        var first = new JsonSettingsStore(path);
        first.Current.LastProfile = "backend";
        first.Current.NormalizeCpu = true;
        first.Current.VisibleServices.Add("iam");
        first.Save();

        var second = new JsonSettingsStore(path);

        Assert.Equal("backend", second.Current.LastProfile);
        Assert.True(second.Current.NormalizeCpu);
        Assert.Equal(new[] { "iam" }, second.Current.VisibleServices);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void The_color_map_round_trips_through_the_settings_document()
    {
        using var temp = new TempDirectory();
        var path = System.IO.Path.Combine(temp.Path, "settings.json");

        var first = new JsonSettingsStore(path);
        ((IServiceColorMapStore)first).Save(new Dictionary<string, int> { ["iam"] = 4, ["core"] = 1 });

        var second = new JsonSettingsStore(path);

        Assert.Equal(4, ((IServiceColorMapStore)second).Load()["iam"]);
        Assert.Equal(1, ((IServiceColorMapStore)second).Load()["core"]);
    }

    [Fact]
    public void A_corrupt_file_is_quarantined_and_defaults_are_used()
    {
        using var temp = new TempDirectory();
        var path = temp.CreateFile("settings.json", "{ this is not json");

        var store = new JsonSettingsStore(path);
        store.Save();

        Assert.False(store.Current.NormalizeCpu);
        Assert.NotEmpty(Directory.GetFiles(temp.Path, "settings.json.bad-*"));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Hand_edited_values_are_clamped_on_load()
    {
        using var temp = new TempDirectory();
        var path = temp.CreateFile(
            "settings.json",
            """
            {
              "logBufferSize": 12,
              "windowWidth": 100,
              "windowHeight": 100,
              "serviceColorSlots": { "iam": 2 }
            }
            """);

        var store = new JsonSettingsStore(path);

        Assert.Equal(500, store.Current.LogBufferSize);
        Assert.Equal(480, store.Current.WindowWidth);
        Assert.Equal(360, store.Current.WindowHeight);
        Assert.Equal(2, store.Current.ServiceColorSlots["iam"]);
    }

    [Fact]
    public void Reload_picks_up_changes_made_by_another_instance()
    {
        using var temp = new TempDirectory();
        var path = System.IO.Path.Combine(temp.Path, "settings.json");

        var writer = new JsonSettingsStore(path);
        var reader = new JsonSettingsStore(path);

        writer.Current.LastProfile = "data";
        writer.Save();
        reader.Reload();

        Assert.Equal("data", reader.Current.LastProfile);
    }
}
