using System.Diagnostics;

namespace DraftLeague.Web.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "Process environment";
}

/// <summary>
/// Runs server/test-watchdog.ps1, so a watchdog change that would kill a healthy
/// server again fails the suite.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class WatchdogScriptTests
{
    private const int TimeoutMs = 60_000;
    private const string ModulePathVariable = "PSModulePath";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "PokemonDraftLeague.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    private static async Task<(int ExitCode, string Output, string Errors)> RunAsync(
        string file,
        params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        // pwsh's module path, inherited through dotnet, stops Windows PowerShell
        // autoloading Get-FileHash.
        if (file == "powershell.exe")
            start.Environment.Remove(ModulePathVariable);
        using var run = Process.Start(start)!;

        using var timeout = new CancellationTokenSource(TimeoutMs);
        var output = run.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = run.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await run.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            run.Kill(entireProcessTree: true);
            Assert.Fail($"{file} did not finish within {TimeoutMs} ms");
        }
        return (run.ExitCode, await output, await errors);
    }

    private static async Task AssertChecksPassAsync()
    {
        var script = Path.Combine(RepoRoot(), "server", "test-watchdog.ps1");
        var (exitCode, printed, errors) = await RunAsync(
            "powershell.exe",
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script);
        Assert.True(exitCode == 0, $"{printed}\n{errors}");
        Assert.Contains("checks passed", printed);
    }

    [Fact]
    public async Task Watchdog_script_checks_pass()
    {
        if (!OperatingSystem.IsWindows()) return;

        await AssertChecksPassAsync();
    }

    [Fact]
    public async Task Watchdog_script_checks_pass_when_the_suite_runs_from_pwsh()
    {
        if (!OperatingSystem.IsWindows()) return;

        string pwshModulePath;
        try
        {
            var (_, printed, _) = await RunAsync("pwsh", "-NoProfile", "-Command", "$env:" + ModulePathVariable);
            pwshModulePath = printed.Trim();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return;
        }

        var inherited = Environment.GetEnvironmentVariable(ModulePathVariable);
        Environment.SetEnvironmentVariable(ModulePathVariable, pwshModulePath);
        try
        {
            await AssertChecksPassAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ModulePathVariable, inherited);
        }
    }
}
