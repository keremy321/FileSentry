using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace FileSentry.IntegrationTests;

// Publishes the API like the Dockerfile does, and starts it from there without anything that the tests or
// this machine would add. ApiProcess needs a database and starts the files of the test project.
public sealed partial class PublishedApi : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("filesentry-published-").FullName;

    private string Files => Path.Combine(_root, "app");

    public async Task InitializeAsync()
    {
        string repository = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repository, "FileSentry.slnx")))
        {
            repository = Path.GetDirectoryName(repository)!;
        }

        string configuration = typeof(PublishedApi).Assembly
            .GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var start = new ProcessStartInfo("dotnet",
        [
            "publish", "src/FileSentry.Api/FileSentry.Api.csproj", "--configuration", configuration,
            "--no-build", "--output", Files, "/p:UseAppHost=false", "-nodeReuse:false"
        ])
        {
            WorkingDirectory = repository,
            RedirectStandardOutput = true
        };
        using Process publish = Process.Start(start)!;
        string output = await publish.StandardOutput.ReadToEndAsync();
        await publish.WaitForExitAsync();
        Assert.True(publish.ExitCode == 0, output);
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    public string ReadDefaults() => File.ReadAllText(Path.Combine(Files, "appsettings.json"));

    internal async Task<Run> StartAsync(
        IReadOnlyDictionary<string, string> environment,
        string[]? arguments = null,
        IReadOnlyDictionary<string, string>? files = null)
    {
        // A new working directory with the published settings, because the API reads its files from there. It is
        // deep enough that the default of Storage:RootPath, "../../data", stays inside of the root of the run.
        string root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        string directory = Directory.CreateDirectory(Path.Combine(root, "a", "app")).FullName;
        foreach (string file in Directory.GetFiles(Files, "appsettings*.json"))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        }

        foreach ((string name, string content) in files ?? new Dictionary<string, string>())
        {
            File.WriteAllText(Path.Combine(directory, name), content);
        }

        var start = new ProcessStartInfo("dotnet", [Path.Combine(Files, "FileSentry.Api.dll"), .. arguments ?? []])
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string?[] kept = [.. new[] { "PATH", "DOTNET_ROOT" }.Select(Environment.GetEnvironmentVariable)];
        start.Environment.Clear();
        start.Environment["PATH"] = kept[0];
        start.Environment["DOTNET_ROOT"] = kept[1];
        start.Environment["HOME"] = root;
        start.Environment["TMPDIR"] = root;
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        // Some machines allow only a few watched files.
        start.Environment["DOTNET_hostBuilder__reloadConfigOnChange"] = "false";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        foreach ((string key, string value) in environment)
        {
            start.Environment[key] = value;
        }

        string[] before = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories);
        var run = new Run(start, () => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Except(before));
        await run.StartedOrStopped;
        return run;
    }

    internal sealed partial class Run : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentQueue<string> _output = new();
        private readonly TaskCompletionSource<Uri?> _address = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<IEnumerable<string>> _getCreatedFiles;

        public Run(ProcessStartInfo start, Func<IEnumerable<string>> getCreatedFiles)
        {
            _getCreatedFiles = getCreatedFiles;
            _process = Process.Start(start)!;
            _process.OutputDataReceived += (_, line) => OnOutput(line.Data);
            _process.ErrorDataReceived += (_, line) => OnOutput(line.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        // Also waits for the rest of the output of a process that stopped.
        public Task StartedOrStopped => Task.WhenAny(_address.Task, _process.WaitForExitAsync())
            .WaitAsync(TimeSpan.FromSeconds(60));

        public Uri? Address => _address.Task.IsCompleted ? _address.Task.Result : null;

        public string Output => string.Join('\n', _output);

        public IEnumerable<string> CreatedFiles => _getCreatedFiles();

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill();
                await _process.WaitForExitAsync();
            }

            _process.Dispose();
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
                _address.TrySetResult(new Uri(match.Groups[1].Value));
            }
        }

        [GeneratedRegex(@"Now listening on: (http://127\.0\.0\.1:\d+)")]
        private static partial Regex ListeningLine();
    }
}
