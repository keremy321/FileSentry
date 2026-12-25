using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FileSentry.IntegrationTests;

// Runs the API as its own process with Kestrel. Needed where a test depends on environment variables,
// on metrics that are global in a process, on --migrate, or on how the process stops.
internal sealed partial class ApiProcess : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();
    private readonly TaskCompletionSource<Uri> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _storageRoot = Path.Combine(Path.GetTempPath(), $"filesentry-process-{Guid.NewGuid():N}");

    private ApiProcess(
        AuthenticationApiFactory factory, IReadOnlyDictionary<string, string> environment, string[] arguments)
    {
        IConfiguration configuration = factory.Services.GetRequiredService<IConfiguration>();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "FileSentry.Api.dll"));
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        foreach (string key in new[] { "ConnectionStrings:PostgreSql", "ClamAV:Host", "ClamAV:Port", "Jwt:SigningKey" })
        {
            start.Environment[key.Replace(":", "__")] = configuration[key];
        }

        start.Environment["Storage__RootPath"] = _storageRoot;
        StorageMaintenanceTestContext.MarkStorage(factory, _storageRoot);
        start.Environment["ScannerWorker__Enabled"] = "false";
        start.Environment["StorageMaintenance__Enabled"] = "false";
        foreach ((string key, string value) in environment)
        {
            start.Environment[key] = value;
        }

        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, line) => OnOutput(line.Data);
        _process.ErrorDataReceived += (_, line) => OnOutput(line.Data);
        _process.Exited += (_, _) => _listening.TrySetException(
            new InvalidOperationException("The API stopped before it was ready: " + Output));
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public string StorageRoot => _storageRoot;

    public string Output => string.Join('\n', _output);

    public long WorkingSetBytes
    {
        get
        {
            _process.Refresh();
            return _process.WorkingSet64;
        }
    }

    // Linux keeps 15 characters of a thread name.
    public IEnumerable<string> ThreadNames =>
        Directory.GetDirectories($"/proc/{_process.Id}/task")
            .Select(task => File.ReadAllText(Path.Combine(task, "comm")).Trim());

    public static async Task<(ApiProcess Process, HttpClient Client)> StartAsync(
        AuthenticationApiFactory factory, IReadOnlyDictionary<string, string> environment)
    {
        var api = new ApiProcess(factory, environment, []);
        try
        {
            return (api, new HttpClient { BaseAddress = await api._listening.Task.WaitAsync(StartTimeout) });
        }
        catch
        {
            await api.DisposeAsync();
            throw;
        }
    }

    public static async Task<(int ExitCode, string Output)> RunMigrationAsync(
        AuthenticationApiFactory factory, IReadOnlyDictionary<string, string> environment)
    {
        await using var api = new ApiProcess(factory, environment, ["--migrate"]);
        await api._process.WaitForExitAsync().WaitAsync(StartTimeout);
        _ = api._listening.Task.Exception;
        return (api._process.ExitCode, api.Output);
    }

    // Stops like Docker does, and returns how long that took.
    public async Task<(int ExitCode, TimeSpan Duration)> StopAsync()
    {
        long start = Stopwatch.GetTimestamp();
        using (Process kill = Process.Start("kill", ["-TERM", _process.Id.ToString()]))
        {
            await kill.WaitForExitAsync();
        }

        await _process.WaitForExitAsync().WaitAsync(StartTimeout);
        return (_process.ExitCode, Stopwatch.GetElapsedTime(start));
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill();
            await _process.WaitForExitAsync();
        }

        _process.Dispose();
        if (Directory.Exists(_storageRoot))
        {
            Directory.Delete(_storageRoot, recursive: true);
        }
    }

    private void OnOutput(string? line)
    {
        if (line is null)
        {
            return;
        }

        _output.Enqueue(line);
        if (ListeningLine().Match(line) is { Success: true } match)
        {
            _listening.TrySetResult(new Uri(match.Groups[1].Value));
        }
    }

    [GeneratedRegex(@"Now listening on: (http://127\.0\.0\.1:\d+)")]
    private static partial Regex ListeningLine();
}
