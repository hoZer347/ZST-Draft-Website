using System.Diagnostics;
using System.Text.Json;

namespace DraftLeague.Web.Services;

public sealed record BanCatalogEntry(string Id, string Name, bool Banned);

public sealed record BanCatalog(IReadOnlyList<BanCatalogEntry> Moves, IReadOnlyList<BanCatalogEntry> Items);

/// <summary>Every move and item the league format knows, each with its default legality.</summary>
public interface IBanCatalog
{
    /// <returns>The catalog, or null when it could not be built.</returns>
    Task<BanCatalog?> GetAsync(CancellationToken ct = default);
}

/// <summary>
/// Runs <c>battle-server/scripts/ban-catalog.js</c> and caches its answer until the format
/// definition (<c>custom-formats.js</c>) changes. Any failure returns null and is logged.
/// </summary>
public sealed class NodeBanCatalog(IHostEnvironment env, ILogger<NodeBanCatalog> log) : IBanCatalog
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(2);
    private const int LogTrimLength = 500;

    private readonly SemaphoreSlim m_gate = new(1, 1);
    private BanCatalog? m_catalog;
    private DateTime m_builtFor;

    public async Task<BanCatalog?> GetAsync(CancellationToken ct = default)
    {
        var battleServer = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "battle-server"));
        var script = Path.Combine(battleServer, "scripts", "ban-catalog.js");
        var formats = Path.Combine(battleServer, "showdown-config", "custom-formats.js");
        if (!File.Exists(script) || !File.Exists(formats))
        {
            log.LogWarning("Ban catalog script not found at {Script}", script);
            return null;
        }

        var stamp = File.GetLastWriteTimeUtc(formats);
        await m_gate.WaitAsync(ct);
        try
        {
            if (m_catalog is not null && m_builtFor == stamp) return m_catalog;
            var built = await RunAsync(battleServer, script, ct);
            if (built is null) return null;
            m_catalog = built;
            m_builtFor = stamp;
            return built;
        }
        finally
        {
            m_gate.Release();
        }
    }

    private async Task<BanCatalog?> RunAsync(string battleServer, string script, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "node",
            WorkingDirectory = battleServer,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false),
        };
        psi.ArgumentList.Add(script);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RunTimeout);
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                proc.Kill(true);
                throw;
            }
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (proc.ExitCode != 0)
            {
                log.LogWarning("Ban catalog script exited {Code}: {Err}", proc.ExitCode, Trim(stderr));
                return null;
            }

            var catalog = JsonSerializer.Deserialize<BanCatalog>(stdout, JsonOpts);
            if (catalog is null || catalog.Moves is null || catalog.Items is null)
            {
                log.LogWarning("Ban catalog script returned no catalog");
                return null;
            }
            return catalog;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Ban catalog script timed out");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Ban catalog invocation failed");
            return null;
        }
    }

    private static string Trim(string s) => s.Length > LogTrimLength ? s[..LogTrimLength] + "..." : s;
}
