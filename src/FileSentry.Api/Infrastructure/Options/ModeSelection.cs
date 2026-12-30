using System.Collections;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Persistence;
using Microsoft.Extensions.Configuration.Json;

namespace FileSentry.Api.Infrastructure.Options;

// Chooses the mode once, before any service is registered. Everything that is not certain stops the start.
// Messages name settings, but never their values.
public static class ModeSelection
{
    public const string Key = "FileSentry:Mode";

    // A setting that only Lite has belongs into this section.
    public const string LiteSection = "FileSentry:Lite";

    // Also everything that Lite does not use yet, such as the upload limits. A setting without an effect
    // must not look as if it had one.
    internal static readonly string[] FullSections =
    [
        "ConnectionStrings",
        JwtOptions.SectionName,
        AuthenticationRateLimitOptions.SectionName,
        UploadRateLimitOptions.SectionName,
        UploadLimitOptions.SectionName,
        StorageOptions.SectionName,
        StorageQuotaOptions.SectionName,
        StorageCapacityOptions.SectionName,
        StorageMaintenanceOptions.SectionName,
        ScanBacklogOptions.SectionName,
        ScannerWorkerOptions.SectionName
    ];

    private const string DefaultsFile = "appsettings.json";

    // As WebApplication.CreateBuilder reads them.
    private static readonly string[] VariablePrefixes = ["ASPNETCORE_", "DOTNET_"];

    internal static readonly string[] FullCommands =
    [
        DatabaseMigrationRunner.CommandArgument,
        StorageAcceptCommand.CommandArgument,
        DocumentCheckCommand.CommandArgument
    ];

    public static FileSentryMode Choose(IConfigurationRoot configuration, string[] args, IDictionary environment)
    {
        (string Key, string? Value)[] arguments = [.. GetArguments(args)];
        (string Key, string? Value)[] settings =
        [
            .. GetConfiguredSettings(configuration),
            .. GetVariables(environment),
            // An argument without ":" is no setting of FileSentry. It can be a value, such as the path /storage.
            .. arguments.Where(argument => argument.Key.Contains(ConfigurationPath.KeyDelimiter))
        ];

        // A key below the mode, such as an entry of a list, is not a valid mode either.
        FileSentryMode mode = GetMode([.. settings.Where(setting => IsWithin(setting.Key, Key))
            .Select(setting => setting.Key.Length == Key.Length ? setting.Value : null)]);

        string[] otherSections = mode == FileSentryMode.Lite ? FullSections : [LiteSection];
        string[] otherSettings = settings
            .Select(setting => setting.Key)
            .Where(key => otherSections.Any(section => IsWithin(key, section)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (otherSettings.Length != 0)
        {
            throw new InvalidOperationException(
                $"FileSentry does not start in the mode {mode}, because these settings belong only to the other mode: "
                + $"{string.Join(", ", otherSettings)}. Remove them, or change {Key}.");
        }

        if (mode == FileSentryMode.Lite
            && FullCommands.FirstOrDefault(command => arguments.Any(argument =>
                command.Equals($"--{argument.Key}", StringComparison.OrdinalIgnoreCase))) is { } used)
        {
            throw new InvalidOperationException($"The command {used} belongs only to the mode Full. Change {Key}.");
        }

        return mode;
    }

    private static FileSentryMode GetMode(string?[] values)
    {
        if (values.Any(value => value is not (nameof(FileSentryMode.Full) or nameof(FileSentryMode.Lite))))
        {
            throw new InvalidOperationException(
                $"{Key} must be exactly {nameof(FileSentryMode.Full)} or {nameof(FileSentryMode.Lite)}. "
                + $"Remove the setting to use {nameof(FileSentryMode.Full)}.");
        }

        return values.Distinct().Count() switch
        {
            0 => FileSentryMode.Full,
            1 => Enum.Parse<FileSentryMode>(values[0]!),
            _ => throw new InvalidOperationException($"{Key} is set to different modes. Set it in one place.")
        };
    }

    // The configuration loses some arguments, for example without a value, or after one like --migrate, which
    // takes the next argument as its value. So every argument that can be a setting is read here.
    private static IEnumerable<(string Key, string? Value)> GetArguments(string[] args)
    {
        for (int index = 0; index < args.Length; index++)
        {
            string[] parts = args[index].TrimStart('-', '/').Split('=', 2);
            string key = Normalize(parts[0]);

            // The value of the argument before it. The mode always counts, so that it can never be lost.
            bool isValue = index > 0 && TakesNextArgument(args[index - 1])
                && parts.Length == 1 && args[index].IndexOfAny(['-', '/']) != 0;
            if (!isValue || IsWithin(key, Key))
            {
                yield return (key, parts.Length == 2 ? parts[1] : args.ElementAtOrDefault(index + 1));
            }
        }
    }

    private static bool TakesNextArgument(string argument) =>
        (argument.StartsWith("--", StringComparison.Ordinal) || argument.StartsWith('/')) && !argument.Contains('=');

    // The configuration keeps only one of several variables with the same meaning, such as FileSentry__Mode and
    // FILESENTRY__MODE, and which one changes from start to start.
    private static IEnumerable<(string Key, string? Value)> GetVariables(IDictionary environment)
    {
        foreach (DictionaryEntry variable in environment)
        {
            string key = Normalize((string)variable.Key);
            string? prefix = VariablePrefixes.FirstOrDefault(prefix =>
                key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            yield return (key[(prefix?.Length ?? 0)..], (string?)variable.Value);
        }
    }

    // Everything from any source, also if it is empty or if another source replaces it. Only the defaults of
    // FileSentry do not count. An appsettings.json that the operator changed counts where it differs from them.
    private static List<(string Key, string? Value)> GetConfiguredSettings(IConfigurationRoot configuration)
    {
        using Stream defaultsFile = typeof(ModeSelection).Assembly.GetManifestResourceStream(DefaultsFile)!;
        IConfigurationProvider defaults = new ConfigurationBuilder().AddJsonStream(defaultsFile).Build().Providers.Single();

        var settings = new List<(string, string?)>();
        foreach (IConfigurationProvider provider in configuration.Providers)
        {
            bool isDefaultsFile = provider is JsonConfigurationProvider { Source.Path: DefaultsFile };
            foreach (string key in GetKeys(provider, parent: null))
            {
                if (provider.TryGet(key, out string? value)
                    && !(isDefaultsFile && defaults.TryGet(key, out string? defaultValue) && value == defaultValue))
                {
                    settings.Add((Normalize(key), value));
                }
            }
        }

        return settings;
    }

    private static IEnumerable<string> GetKeys(IConfigurationProvider provider, string? parent)
    {
        foreach (string child in provider.GetChildKeys([], parent).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Each step reads all keys again. That takes seconds with thousands of other variables.
            if (parent is null
                && !FullSections.Append("FileSentry").Any(section => IsWithin(Normalize(child), section)))
            {
                continue;
            }

            string key = parent is null ? child : ConfigurationPath.Combine(parent, child);
            yield return key;
            foreach (string descendant in GetKeys(provider, key))
            {
                yield return descendant;
            }
        }
    }

    // Only environment variables may use "__". Somebody who uses it elsewhere means the same setting.
    private static string Normalize(string key) => key.Replace("__", ConfigurationPath.KeyDelimiter);

    private static bool IsWithin(string key, string section) =>
        key.StartsWith(section, StringComparison.OrdinalIgnoreCase)
        && (key.Length == section.Length || key[section.Length] == ConfigurationPath.KeyDelimiter[0]);
}
