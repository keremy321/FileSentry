using System.Collections;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using FileSentry.Api.Lite;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FileSentry.UnitTests;

// ModeStartTests covers the real sources, such as environment variables, with the published files.
public sealed class ModeSelectionTests
{
    private const string Value = "the-value-of-the-operator";

    // Both modes have them. The last ones belong to the framework.
    private static readonly string[] SharedSections =
        ["ClamAV", "ServiceAuthentication", "Telemetry", "TrustedProxies", "Logging", "AllowedHosts"];

    private static readonly Type[] FullOnlyTypes =
    [
        typeof(FileAccessService),
        typeof(FileIngestionService),
        typeof(AuditEventWriter),
        typeof(OwnerUploadLimiter),
        typeof(IngestionCommitResolver),
        typeof(StorageQuotaPolicy),
        typeof(StorageQuotaService),
        typeof(StorageCapacityGuard),
        typeof(StorageCapacityService),
        typeof(StorageSpaceSampler),
        typeof(ScanBacklogGuard),
        typeof(ScanBacklogService),
        typeof(ScanWakeUpSignal),
        typeof(FileScanWorkflowService),
        typeof(FileScanProcessor),
        typeof(StoragePathProvider),
        typeof(JwtTokenService),
        typeof(SharedDatabaseCheck),
        typeof(ServiceIdentityProvisioner),
        typeof(UnchargedStorageMeasurement),
        typeof(WorkerHealth),
        typeof(WorkerWatchdog),
        typeof(FileScannerBackgroundService),
        typeof(StorageMaintenanceBackgroundService),
        typeof(DatabaseSampler),
        typeof(PostgreSqlOptions)
    ];

    [Theory]
    [InlineData(null, FileSentryMode.Full)]
    [InlineData("Full", FileSentryMode.Full)]
    [InlineData("Lite", FileSentryMode.Lite)]
    public void Mode_IsFullOnlyWithoutASettingOrByName(string? value, FileSentryMode expected)
    {
        Assert.Equal(expected, Choose(value is null ? [] : [Setting("FileSentry:Mode", value)]));
        Assert.Equal(expected, Choose(value is null ? [] : [Setting("filesentry:MODE", value)]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("lite")]
    [InlineData("LITE")]
    [InlineData("full")]
    [InlineData("Lite ")]
    [InlineData("\"Lite\"")]
    [InlineData("1")]
    [InlineData("Full,Lite")]
    [InlineData(Value)]
    public void OtherValues_StopTheStart(string? value) =>
        AssertStops("FileSentry:Mode must be exactly Full or Lite", [Setting("FileSentry:Mode", value)]);

    [Theory]
    [InlineData("FileSentry:Mode:0", "Lite")]
    [InlineData("FileSentry:Mode:Name", "Full")]
    public void ModeThatIsNotOneValue_StopsTheStart(string key, string value) =>
        AssertStops("FileSentry:Mode must be exactly Full or Lite", [Setting(key, value)]);

    [Fact]
    public void Sources_MustAgreeOnTheMode()
    {
        AssertStops(
            "FileSentry:Mode is set to different modes",
            [Setting("FileSentry:Mode", "Lite")],
            [Setting("FileSentry:Mode", "Full")]);
        AssertStops(
            "FileSentry:Mode must be exactly Full or Lite",
            [Setting("FileSentry:Mode", "")],
            [Setting("FileSentry:Mode", "Lite")]);
        // Not an environment variable, so .NET does not read it as FileSentry:Mode.
        AssertStops(
            "FileSentry:Mode is set to different modes",
            [Setting("FileSentry:Mode", "Lite")],
            [Setting("FileSentry__Mode", "Full")]);
        Assert.Equal(
            FileSentryMode.Lite,
            Choose([Setting("FileSentry:Mode", "Lite")], [Setting("FileSentry:Mode", "Lite")]));
    }

    [Fact]
    public void Lite_RefusesEverySettingThatBelongsOnlyToFull_WithoutItsValue()
    {
        Assert.NotEmpty(ModeSelection.FullSections);
        foreach (string section in ModeSelection.FullSections)
        {
            foreach (string key in new[] { $"{section}:Any", $"{section.ToLowerInvariant()}:Any:More", $"{section}__Any", section })
            {
                foreach (string? value in new[] { Value, "", null })
                {
                    AssertStops(key.Replace("__", ":"), [Setting("FileSentry:Mode", "Lite")], [Setting(key, value)]);
                }
            }

            Assert.Equal(FileSentryMode.Full, Choose([Setting($"{section}:Any", Value)]));
        }
    }

    [Fact]
    public void Lite_NamesAllSettingsAtOnce()
    {
        AssertStops(
            "belong only to the other mode: ConnectionStrings:PostgreSql, Jwt:SigningKey.",
            [Setting("FileSentry:Mode", "Lite"), Setting("Jwt:SigningKey", Value)],
            [Setting("ConnectionStrings:PostgreSql", Value), Setting("jwt:signingkey", Value)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Full")]
    public void Full_RefusesSettingsThatBelongOnlyToLite(string? mode)
    {
        KeyValuePair<string, string?>[] modeSetting = mode is null ? [] : [Setting("FileSentry:Mode", mode)];

        AssertStops("other mode: FileSentry:Lite:Any", modeSetting, [Setting("FileSentry:Lite:Any", Value)]);
        AssertStops("other mode: FileSentry:Lite:Any", modeSetting, [Setting("FileSentry__Lite__Any", "")]);
        Assert.Equal(
            FileSentryMode.Lite,
            Choose([Setting("FileSentry:Mode", "Lite"), Setting("FileSentry:Lite:Any", Value)]));
    }

    [Fact]
    public void SharedAndUnknownSettings_AreAllowedInBothModes()
    {
        KeyValuePair<string, string?>[] settings =
        [
            .. SharedSections.Select(section => Setting($"{section}:Any", Value)),
            // Applications that use FileSentry have settings with this prefix too, see the examples.
            Setting("FileSentry:BaseUrl", Value),
            Setting("FileSentry:ModeOfOperation", Value),
            Setting("StorageOfAnotherProgram", Value)
        ];

        Assert.Equal(FileSentryMode.Full, Choose(settings));
        Assert.Equal(FileSentryMode.Lite, Choose(settings, [Setting("FileSentry:Mode", "Lite")]));
    }

    // Otherwise a new setting without a decision would silently have no effect in Lite.
    [Fact]
    public void EverySectionIsAssignedToAMode()
    {
        using Stream defaults = typeof(ModeSelection).Assembly.GetManifestResourceStream("appsettings.json")!;
        IEnumerable<string> sections = typeof(ModeSelection).Assembly.GetTypes()
            .Select(type => type.GetField("SectionName")?.GetRawConstantValue())
            .OfType<string>()
            .Where(section => !section.StartsWith(ModeSelection.LiteSection, StringComparison.Ordinal))
            .Concat(new ConfigurationBuilder().AddJsonStream(defaults).Build().GetChildren().Select(section => section.Key));

        Assert.Empty(sections.Except(ModeSelection.FullSections).Except(SharedSections));
        Assert.Empty(ModeSelection.FullSections.Intersect(SharedSections, StringComparer.OrdinalIgnoreCase));
    }

    // Otherwise Lite would ignore a new command and start normally.
    [Fact]
    public void EveryCommandIsAssignedToAMode() => Assert.Equal(
        typeof(ModeSelection).Assembly.GetTypes()
            .Select(type => type.GetField("CommandArgument")?.GetRawConstantValue())
            .OfType<string>()
            .Order(),
        ModeSelection.FullCommands.Order());

    [Fact]
    public void DefaultsFile_CountsOnlyWhereTheOperatorChangedIt()
    {
        string directory = Directory.CreateTempSubdirectory("filesentry-mode-").FullName;
        try
        {
            string file = Path.Combine(directory, "appsettings.json");
            using (Stream defaults = typeof(ModeSelection).Assembly.GetManifestResourceStream("appsettings.json")!)
            using (var reader = new StreamReader(defaults))
            {
                string content = reader.ReadToEnd();
                File.WriteAllText(file, content);
                Assert.Equal(FileSentryMode.Lite, ChooseWithFile("appsettings.json"));

                // The same values in another file are a decision of the operator.
                File.WriteAllText(Path.Combine(directory, "appsettings.Production.json"), content);
                Assert.Contains("Storage:RootPath", GetError(() => ChooseWithFile("appsettings.Production.json")));

                File.WriteAllText(file, content.Replace("../../data", Value));
                Assert.Contains("other mode: Storage:RootPath.", GetError(() => ChooseWithFile("appsettings.json")));

                File.WriteAllText(file, content.Replace("\"RootPath\":", "\"Other\": 1, \"RootPath\":"));
                Assert.Contains("other mode: Storage:Other.", GetError(() => ChooseWithFile("appsettings.json")));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        FileSentryMode ChooseWithFile(string name)
        {
            using var configuration = new ConfigurationManager();
            configuration.SetBasePath(directory).AddJsonFile(name);
            configuration.AddInMemoryCollection([Setting("FileSentry:Mode", "Lite")]);
            return ModeSelection.Choose(configuration, [], new Hashtable());
        }
    }

    // Names of Full that Lite must never register. Both modes may share everything else.
    [Fact]
    public async Task Lite_RegistersNothingOfFull()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        await using WebApplication app = LiteApplication.Build(builder);

        Type[] types = [.. builder.Services
            .SelectMany(service => new[]
            {
                service.ServiceType,
                service.IsKeyedService ? service.KeyedImplementationType : service.ImplementationType,
                service.IsKeyedService ? null : service.ImplementationInstance?.GetType()
            })
            .OfType<Type>()
            // Also the types inside of others, such as DbContextOptions<FileSentryDbContext>.
            .SelectMany(type => type.GetGenericArguments().Append(type))
            .Distinct()];
        Assert.Contains(typeof(Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService), types);
        Assert.DoesNotContain(types, IsOnlyForFull);
        // The client also works without the guard, but then a lack of space for the files of ClamAV is not noticed.
        Assert.Equal(types.Contains(typeof(ClamAvClient)), types.Contains(typeof(ScanSpaceGuard)));

        static bool IsOnlyForFull(Type type)
        {
            string assembly = type.Assembly.GetName().Name!;
            return assembly.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
                || assembly.StartsWith("Npgsql", StringComparison.Ordinal)
                || assembly.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal)
                || assembly.StartsWith("Microsoft.Extensions.Identity", StringComparison.Ordinal)
                || assembly.StartsWith("Microsoft.AspNetCore.Authentication.JwtBearer", StringComparison.Ordinal)
                || type.Namespace is "FileSentry.Api.Persistence" or "FileSentry.Api.Application.Storage"
                || FullOnlyTypes.Contains(type)
                || ModeSelection.FullSections.Contains(type.GetField("SectionName")?.GetRawConstantValue());
        }
    }

    // No request is served without the service key, except the health checks. This is the complete list, so a
    // new route has to be added here, together with a test that it answers nobody without the key.
    [Fact]
    public async Task Lite_HasOnlyTheseRoutes()
    {
        await using WebApplication app = LiteApplication.Build(WebApplication.CreateBuilder());

        Assert.Equal(
            ["/health/live"],
            ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .Select(endpoint => endpoint is RouteEndpoint route ? route.RoutePattern.RawText : endpoint.DisplayName));
    }

    [Theory]
    [InlineData("FORWARDEDHEADERS_ENABLED", "true", "ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    [InlineData("TrustedProxies", "0.0.0.0", "TrustedProxies")]
    public void Lite_RefusesToTrustEverySender_AsFullDoes(string key, string value, string expected)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection([Setting(key, value)]);

        Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => LiteApplication.Build(builder)).Message);
    }

    // The decision is made once at the start. A service that asks for the mode could loosen a rule of Full.
    [Fact]
    public void OnlyTheStartLooksAtTheMode()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "FileSentry.slnx")))
        {
            root = root.Parent!;
        }

        string source = Path.Combine(root.FullName, "src", "FileSentry.Api");
        IEnumerable<string> files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file) is var text
                && (text.Contains("FileSentryMode") || text.Contains("ModeSelection") || text.Contains("FileSentry:Mode")))
            .Select(file => Path.GetFileName(file))
            .Order(StringComparer.Ordinal);

        Assert.Equal(["FileSentryMode.cs", "ModeSelection.cs", "Program.cs"], files);
    }

    // Different variables for Linux, but one key for .NET, which keeps any one of them.
    [Theory]
    [InlineData("FileSentry__Mode", "Full", "FILESENTRY__MODE", "Lite", "is set to different modes")]
    [InlineData("FileSentry__Mode", "Lite", "FileSentry:Mode", "Full", "is set to different modes")]
    [InlineData("ASPNETCORE_FileSentry__Mode", "Full", "aspnetcore_filesentry__mode", "Lite", "is set to different modes")]
    [InlineData("FileSentry__Mode", "Lite", "FILESENTRY__MODE", "lite", "must be exactly Full or Lite")]
    [InlineData("DOTNET_FileSentry__Mode", "Lite", "DOTNET_FileSentry:Mode", "", "must be exactly Full or Lite")]
    public void VariablesWithTheSameMeaning_MustAgree(
        string first, string firstValue, string second, string secondValue, string expected)
    {
        // What .NET may keep: one of the two, here each of them once.
        foreach (string kept in new[] { firstValue, secondValue })
        {
            using var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection([Setting("FileSentry:Mode", kept)]);
            var environment = new Hashtable { [first] = firstValue, [second] = secondValue };
            Assert.Contains(expected, GetError(() => ModeSelection.Choose(configuration, [], environment)));

            environment[second] = firstValue;
            if (kept == firstValue)
            {
                Assert.Equal(Enum.Parse<FileSentryMode>(firstValue), ModeSelection.Choose(configuration, [], environment));
            }
        }
    }

    [Fact]
    public void UnrelatedSettings_AreNotReadInDetail()
    {
        var provider = new RecordingProvider();
        for (int index = 0; index < 100; index++)
        {
            provider.Set($"UNRELATED_{index}", Value);
        }

        provider.Set("FileSentry:Mode", "Lite");
        using var configuration = new ConfigurationManager();
        ((IConfigurationBuilder)configuration).Add(provider);
        provider.Parents.Clear();

        Assert.Equal(FileSentryMode.Lite, ModeSelection.Choose(configuration, [], new Hashtable()));
        Assert.Equal([null, "FileSentry", "FileSentry:Mode"], provider.Parents);
    }

    [Theory]
    [InlineData("--FileSentry:Mode")]
    [InlineData("--migrate --FileSentry:Mode=lite")]
    [InlineData("--accept-storage --filesentry__mode=")]
    public void ModeThatTheCommandLineLoses_StopsTheStart(string arguments) =>
        Assert.Contains(
            "FileSentry:Mode must be exactly Full or Lite",
            GetError(() => ChooseWithArguments(arguments)));

    [Theory]
    [InlineData("--FileSentry:Mode=Lite")]
    [InlineData("--FileSentry:Mode Lite")]
    [InlineData("/filesentry:mode=Lite")]
    [InlineData("FileSentry:Mode=Lite")]
    [InlineData("--FileSentry__Mode=Lite")]
    [InlineData("--anything --FileSentry:Mode=Lite")]
    public void ModeOnTheCommandLine_IsUsed(string arguments) =>
        Assert.Equal(FileSentryMode.Lite, ChooseWithArguments(arguments));

    [Theory]
    [InlineData("--migrate")]
    [InlineData("--accept-storage")]
    [InlineData("--check-documents")]
    public void CommandsOfFull_StopLite(string command)
    {
        foreach (string arguments in new[]
        {
            $"--FileSentry:Mode=Lite {command}",
            $"{command} --FileSentry:Mode=Lite",
            $"--FileSentry:Mode=Lite {command} {Value}",
            $"--FileSentry:Mode=Lite {command}=true",
            $"--FileSentry:Mode=Lite --anything {command}",
            $"--FileSentry:Mode=Lite /{command.TrimStart('-')}"
        })
        {
            Assert.Contains(command, GetError(() => ChooseWithArguments(arguments)));
        }

        Assert.Equal(FileSentryMode.Full, ChooseWithArguments($"{command} {Value}"));
    }

    // The configuration ignores all of these.
    [Theory]
    [InlineData("--Storage:RootPath")]
    [InlineData("-Storage:RootPath " + Value)]
    [InlineData("Storage:RootPath " + Value)]
    [InlineData("--anything --Storage:RootPath=" + Value)]
    [InlineData("--Storage__RootPath")]
    public void ArgumentsOfFullThatDotNetLoses_StopLite(string arguments)
    {
        Assert.Contains(
            "other mode: Storage:RootPath.",
            GetError(() => ChooseWithArguments($"--FileSentry:Mode=Lite {arguments}")));
        Assert.Equal(FileSentryMode.Full, ChooseWithArguments(arguments));
    }

    [Theory]
    [InlineData("--FileSentry:Lite:Any")]
    [InlineData("--anything --FileSentry:Lite:Any=" + Value)]
    public void ArgumentsOfLiteThatDotNetLoses_StopFull(string arguments) => Assert.Contains(
        "other mode: FileSentry:Lite:Any.", GetError(() => ChooseWithArguments(arguments)));

    // These are values, also if they look like a setting of the other mode.
    [Theory]
    [InlineData("--Jwt:Issuer FileSentry:Lite", FileSentryMode.Full)]
    [InlineData("--Jwt:SigningKey FileSentry:Lite:" + Value, FileSentryMode.Full)]
    [InlineData("/Jwt:SigningKey FileSentry__Lite__" + Value, FileSentryMode.Full)]
    [InlineData("--FileSentry:Mode=Lite --ServiceAuthentication:ApiKey Jwt:" + Value, FileSentryMode.Lite)]
    [InlineData("--FileSentry:Mode Lite --ServiceAuthentication:ServiceName migrate", FileSentryMode.Lite)]
    public void ValuesOfOtherArguments_AreNoSettings(string arguments, FileSentryMode expected) =>
        Assert.Equal(expected, ChooseWithArguments(arguments));

    // GetError checks that the value is not in the message.
    [Theory]
    [InlineData("--Jwt:SigningKey FileSentry:Lite:" + Value + " --FileSentry:Lite:Any", "FileSentry:Lite:Any.")]
    [InlineData("--FileSentry:Mode=Lite --ServiceAuthentication:ApiKey Jwt:" + Value + " --Jwt:Issuer", "Jwt:Issuer.")]
    public void ValuesOfOtherArguments_AreNotInTheMessage(string arguments, string expected) =>
        Assert.Contains($"other mode: {expected}", GetError(() => ChooseWithArguments(arguments)));

    [Theory]
    [InlineData("--anything FileSentry:Mode=Lite")]
    [InlineData("--anything FileSentry:Mode Lite")]
    [InlineData("--anything filesentry__mode Lite")]
    [InlineData("--anything --FileSentry:Mode Lite")]
    [InlineData("/anything FileSentry:Mode Lite")]
    [InlineData("--Logging:Any=text FileSentry:Mode Lite")]
    public void ModeAfterAnotherArgument_IsNotLost(string arguments)
    {
        Assert.Equal(FileSentryMode.Lite, ChooseWithArguments(arguments));
        Assert.Contains(
            "FileSentry:Mode must be exactly Full or Lite",
            GetError(() => ChooseWithArguments(arguments.Replace("Lite", Value))));
        Assert.Contains(
            "The command --migrate",
            GetError(() => ChooseWithArguments($"--migrate {arguments[(arguments.IndexOf(' ') + 1)..]}")));
    }

    [Theory]
    [InlineData("--contentRoot /storage")]
    [InlineData("--urls http://127.0.0.1:0 --FileSentry:BaseUrl")]
    [InlineData("-x text --Logging:LogLevel:Default Debug")]
    public void OtherArguments_AreAllowedInBothModes(string arguments)
    {
        Assert.Equal(FileSentryMode.Full, ChooseWithArguments(arguments));
        Assert.Equal(FileSentryMode.Lite, ChooseWithArguments($"--FileSentry:Mode=Lite {arguments}"));
    }

    private static FileSentryMode ChooseWithArguments(string arguments)
    {
        string[] args = arguments.Split(' ');
        using var configuration = new ConfigurationManager();
        configuration.AddCommandLine(args);
        return ModeSelection.Choose(configuration, args, new Hashtable());
    }

    private static FileSentryMode Choose(params KeyValuePair<string, string?>[][] sources)
    {
        using var configuration = new ConfigurationManager();
        foreach (KeyValuePair<string, string?>[] source in sources)
        {
            configuration.AddInMemoryCollection(source);
        }

        return ModeSelection.Choose(configuration, [], new Hashtable());
    }

    private static void AssertStops(string message, params KeyValuePair<string, string?>[][] sources) =>
        Assert.Contains(message, GetError(() => Choose(sources)));

    private static string GetError(Func<FileSentryMode> choose)
    {
        string message = Assert.Throws<InvalidOperationException>(() => _ = choose()).Message;
        Assert.DoesNotContain(Value, message);
        return message;
    }

    private static KeyValuePair<string, string?> Setting(string key, string? value) => new(key, value);

    private sealed class RecordingProvider : ConfigurationProvider, IConfigurationSource
    {
        public List<string?> Parents { get; } = [];

        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
        {
            Parents.Add(parentPath);
            return base.GetChildKeys(earlierKeys, parentPath);
        }
    }
}
