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
    private static readonly string[] FullCommands =
        [DatabaseMigrationRunner.CommandArgument, StorageAcceptCommand.CommandArgument];

    public static FileSentryMode Choose(IConfigurationRoot configuration, string[] args)
    {
        List<(string Key, string? Value)> settings = GetOperatorSettings(configuration);
        FileSentryMode mode = GetMode([
            // A key below the mode, such as an entry of a list, is not a valid mode either.
            .. settings.Where(setting => IsWithin(setting.Key, Key))
                .Select(setting => setting.Key.Length == Key.Length ? setting.Value : null),
            .. GetModesFromArguments(args)
        ]);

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
            && FullCommands.FirstOrDefault(command => args.Contains(command, StringComparer.OrdinalIgnoreCase)) is { } used)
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

    // The configuration ignores an argument without a value, and takes the argument after one like --migrate
    // as its value. The mode would be lost in both cases, and Full would start.
    private static IEnumerable<string?> GetModesFromArguments(string[] args)
    {
        for (int index = 0; index < args.Length; index++)
        {
            string[] parts = args[index].TrimStart('-', '/').Split('=', 2);
            if (IsWithin(Normalize(parts[0]), Key))
            {
                yield return parts.Length == 2 ? parts[1] : args.ElementAtOrDefault(index + 1);
            }
        }
    }

    // Everything from any source, also if it is empty or if another source replaces it. Only the defaults of
    // FileSentry do not count. An appsettings.json that the operator changed counts where it differs from them.
    private static List<(string Key, string? Value)> GetOperatorSettings(IConfigurationRoot configuration)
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
