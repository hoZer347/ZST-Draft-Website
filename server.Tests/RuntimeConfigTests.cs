using DraftLeague.Web.Api;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace DraftLeague.Web.Tests;

public sealed class RuntimeConfigTests(DraftLeagueFactory factory) : IClassFixture<DraftLeagueFactory>
{
    private const string ClientUrl = "http://127.0.0.1:8831";
    private const string SnapshotDir = @"D:\demo\snapshots";

    private static IConfiguration Config(string key, string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

    [Fact]
    public void Script_is_empty_without_a_client_url()
    {
        Assert.Equal(string.Empty, RuntimeConfigApi.Script(Config(RuntimeConfigApi.ClientUrlKey, null)));
        Assert.Equal(string.Empty, RuntimeConfigApi.Script(Config(RuntimeConfigApi.ClientUrlKey, "")));
    }

    [Fact]
    public void Script_sets_the_teambuilder_host_without_a_trailing_slash()
    {
        var script = RuntimeConfigApi.Script(Config(RuntimeConfigApi.ClientUrlKey, ClientUrl + "/"));

        Assert.Contains($"teambuilderHost: \"{ClientUrl}\"", script);
        Assert.StartsWith("window.DRAFT_CONFIG = Object.assign(window.DRAFT_CONFIG || {}", script);
    }

    [Fact]
    public void Script_escapes_a_url_that_could_close_the_script()
    {
        var script = RuntimeConfigApi.Script(Config(RuntimeConfigApi.ClientUrlKey, "http://x/</script><script>alert(1)"));

        Assert.DoesNotContain("</script>", script);
    }

    [Fact]
    public async Task Endpoint_serves_the_configured_host_uncached()
    {
        using var app = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { [RuntimeConfigApi.ClientUrlKey] = ClientUrl })));

        var res = await app.CreateClient().GetAsync(RuntimeConfigApi.Route);

        res.EnsureSuccessStatusCode();
        Assert.Equal("text/javascript", res.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-cache", res.Headers.CacheControl?.ToString());
        Assert.Contains(ClientUrl, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Endpoint_is_empty_on_an_instance_without_its_own_client()
    {
        var res = await factory.CreateClient().GetAsync(RuntimeConfigApi.Route);

        res.EnsureSuccessStatusCode();
        Assert.Equal(string.Empty, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Snapshot_folder_comes_from_config()
    {
        Assert.Equal(SnapshotDir, SnapshotScheduler.FolderFor(Config(SnapshotScheduler.FolderKey, SnapshotDir)));
    }

    [Fact]
    public void Snapshot_folder_defaults_to_the_desktop()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DraftLeagueSnapshots");

        Assert.Equal(expected, SnapshotScheduler.FolderFor(Config(SnapshotScheduler.FolderKey, null)));
    }
}
