using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;

namespace Jalium.UI.Tests;

public class AndroidHostDefaultsTests
{
    private const string Reload = "hostBuilder:reloadConfigOnChange";

    [Fact]
    public void WindowsWorkingSetTimerIsNeverInstalledOnMobileOrUnix()
    {
        const string variable = "JALIUM_WORKING_SET_TRIM";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            // Even an explicit request cannot enable the Win32 calls on another OS.
            Environment.SetEnvironmentVariable(variable, "auto");
            using var controller = WorkingSetTrimController.TryCreateFromEnvironment();
            Assert.Equal(OperatingSystem.IsWindows(), controller != null);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public void DefaultHostLoadsSettingsWithoutStartingFileWatchers()
    {
        var settings = new HostApplicationBuilderSettings { Args = ["--probe", "ok"] };
        AppBuilder.ApplyAndroidHostDefaults(settings);

        var builder = new HostApplicationBuilder(settings);
        using var host = builder.Build();
        var sources = builder.Configuration.Sources.OfType<JsonConfigurationSource>()
            .Where(source => source.Path?.StartsWith("appsettings.", StringComparison.Ordinal) == true)
            .ToList();
        Assert.Contains(sources, source => source.Path == "appsettings.json");
        Assert.All(sources, source => Assert.False(source.ReloadOnChange));
        Assert.Equal("ok", builder.Configuration["probe"]);
    }

    [Fact]
    public void ExplicitReloadPolicyAndCustomRootsArePreserved()
    {
        foreach (string key in new[] { Reload, HostDefaults.ContentRootKey })
        {
            using var config = new ConfigurationManager();
            config.AddInMemoryCollection([new(key, key == Reload ? "true" : AppContext.BaseDirectory)]);
            int count = config.Sources.Count;
            var settings = new HostApplicationBuilderSettings { Configuration = config };
            AppBuilder.ApplyAndroidHostDefaults(settings);
            Assert.Same(config, settings.Configuration);
            Assert.Equal(count, config.Sources.Count);
            Assert.Equal(key == Reload ? "true" : null, config[Reload]);
        }
        var rooted = new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory };
        var bare = new HostApplicationBuilderSettings { DisableDefaults = true };
        AppBuilder.ApplyAndroidHostDefaults(rooted);
        AppBuilder.ApplyAndroidHostDefaults(bare);
        Assert.Null(rooted.Configuration);
        Assert.Null(bare.Configuration);
    }
}
