using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Lite;
using Microsoft.AspNetCore.Builder;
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
            return ModeSelection.Choose(configuration, []);
        }
    }

    // Lite has no service of its own yet. Whatever is added later must not bring back anything of Full.
    [Fact]
    public async Task Lite_RegistersNothingOfFull()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        await using WebApplication app = LiteApplication.Build(builder);

        string[] assemblies = [.. builder.Services
            .SelectMany(service => new[]
            {
                service.ServiceType,
                service.IsKeyedService ? service.KeyedImplementationType : service.ImplementationType,
                service.IsKeyedService ? null : service.ImplementationInstance?.GetType()
            })
            .OfType<Type>()
            .Select(type => type.Assembly.GetName().Name!)
            .Distinct()];
        Assert.Contains("Microsoft.AspNetCore.Hosting", assemblies);
        Assert.DoesNotContain(assemblies, name =>
            name.StartsWith("FileSentry", StringComparison.Ordinal)
            || name.Contains("EntityFrameworkCore", StringComparison.Ordinal)
            || name.Contains("Npgsql", StringComparison.Ordinal)
            || name.Contains("Identity", StringComparison.Ordinal)
            || name.Contains("Authentication", StringComparison.Ordinal)
            || name.Contains("Mvc", StringComparison.Ordinal)
            || name.Contains("DataProtection", StringComparison.Ordinal));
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
    public void CommandsOfFull_StopLite(string command)
    {
        foreach (string arguments in new[]
        {
            $"--FileSentry:Mode=Lite {command}",
            $"{command} --FileSentry:Mode=Lite",
            $"--FileSentry:Mode=Lite {command} {Value}"
        })
        {
            Assert.Contains(command, GetError(() => ChooseWithArguments(arguments)));
        }

        Assert.Equal(FileSentryMode.Full, ChooseWithArguments($"{command} {Value}"));
    }

    private static FileSentryMode ChooseWithArguments(string arguments)
    {
        string[] args = arguments.Split(' ');
        using var configuration = new ConfigurationManager();
        configuration.AddCommandLine(args);
        return ModeSelection.Choose(configuration, args);
    }

    private static FileSentryMode Choose(params KeyValuePair<string, string?>[][] sources)
    {
        using var configuration = new ConfigurationManager();
        foreach (KeyValuePair<string, string?>[] source in sources)
        {
            configuration.AddInMemoryCollection(source);
        }

        return ModeSelection.Choose(configuration, []);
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
}
