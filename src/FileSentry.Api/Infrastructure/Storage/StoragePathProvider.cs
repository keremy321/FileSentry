using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Storage;

// Supplies the random identifier of each generated temp name. Production uses
// Guid.NewGuid; tests register a fixed source to force name collisions deterministically.
public delegate Guid TempIdentifierSource();

public sealed class StoragePathProvider
{
    private readonly TempIdentifierSource _newTempIdentifier;

    public StoragePathProvider(
        IOptions<StorageOptions> options,
        IHostEnvironment hostEnvironment,
        TempIdentifierSource? tempIdentifierSource = null)
    {
        _newTempIdentifier = tempIdentifierSource ?? Guid.NewGuid;
        string configuredRoot = options.Value.RootPath;
        string candidateRoot = Path.IsPathRooted(configuredRoot)
            ? configuredRoot
            : Path.Combine(hostEnvironment.ContentRootPath, configuredRoot);
        RootPath = Path.GetFullPath(candidateRoot);

        string webRootPath = Path.GetFullPath(
            hostEnvironment is IWebHostEnvironment webHostEnvironment
                && !string.IsNullOrWhiteSpace(webHostEnvironment.WebRootPath)
                    ? webHostEnvironment.WebRootPath
                    : Path.Combine(hostEnvironment.ContentRootPath, "wwwroot"));

        if (IsPathWithin(RootPath, webRootPath))
        {
            throw new InvalidOperationException(
                "Storage:RootPath must not be located inside the web root.");
        }

        TempRootPath = Path.Combine(RootPath, "temp");
        QuarantineRootPath = Path.Combine(RootPath, "quarantine");
        CleanRootPath = Path.Combine(RootPath, "clean");
        Directory.CreateDirectory(TempRootPath);
        Directory.CreateDirectory(QuarantineRootPath);
        Directory.CreateDirectory(CleanRootPath);
    }

    public string RootPath { get; }

    public string TempRootPath { get; }

    public string QuarantineRootPath { get; }

    public string CleanRootPath { get; }

    public string GetAreaPath(StorageArea area) => area switch
    {
        StorageArea.Temp => TempRootPath,
        StorageArea.Quarantine => QuarantineRootPath,
        StorageArea.Clean => CleanRootPath,
        _ => throw new ArgumentOutOfRangeException(nameof(area))
    };

    public const string StorageNameSuffix = ".quarantine";

    public const string TempNameSuffix = ".tmp";

    // Added to a storage name for the copy in clean storage that a promotion is still writing.
    public const string PromotionNameSuffix = ".promoting";

    // Generated names are a lowercase 32-digit "N"-format GUID followed by a fixed suffix.
    private const int GeneratedIdentifierLength = 32;

    public string CreateTempPath() => Path.Combine(
        TempRootPath,
        $"{_newTempIdentifier():N}{TempNameSuffix}");

    public string CreateStorageName(Guid fileId) => $"{fileId:N}{StorageNameSuffix}";

    // Accepts only the exact canonical form produced by CreateStorageName, so uppercase,
    // braces, hyphens, separators, whitespace, and additional suffixes are all rejected.
    public static bool TryParseStorageName(string? name, out Guid fileId) =>
        TryParseGeneratedName(name, StorageNameSuffix, out fileId);

    // Accepts only the canonical storage name followed by the promotion suffix.
    public static bool TryParsePromotionName(string? name, out Guid fileId) =>
        TryParseGeneratedName(name, StorageNameSuffix + PromotionNameSuffix, out fileId);

    // Accepts only the exact canonical form produced by CreateTempPath.
    public static bool IsTempName(string? name) =>
        TryParseGeneratedName(name, TempNameSuffix, out _);

    public string GetTempPath(string tempName)
    {
        return GetContainedPath(TempRootPath, tempName);
    }

    public string GetQuarantinePath(string storageName)
    {
        return GetContainedPath(QuarantineRootPath, storageName);
    }

    public string GetCleanPath(string storageName)
    {
        return GetContainedPath(CleanRootPath, storageName);
    }

    // The temporary name of the one copy a promotion of this file can be writing. It is fixed, so
    // recovery and deletion find a leftover without listing the area.
    public string GetPromotionPath(string storageName)
    {
        return GetContainedPath(CleanRootPath, storageName + PromotionNameSuffix);
    }

    private static string GetContainedPath(string rootPath, string storageName)
    {
        string candidatePath = Path.GetFullPath(
            Path.Combine(rootPath, storageName));
        if (!IsPathWithin(candidatePath, rootPath))
        {
            throw new InvalidOperationException("Generated storage path escaped its trusted root.");
        }

        return candidatePath;
    }

    private static bool TryParseGeneratedName(string? name, string suffix, out Guid identifier)
    {
        identifier = Guid.Empty;
        if (name is null
            || name.Length != GeneratedIdentifierLength + suffix.Length
            || !name.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> identifierText = name.AsSpan(0, GeneratedIdentifierLength);
        if (!Guid.TryParseExact(identifierText, "N", out Guid parsed)
            || !identifierText.SequenceEqual(parsed.ToString("N")))
        {
            return false;
        }

        identifier = parsed;
        return true;
    }

    private static bool IsPathWithin(string candidatePath, string parentPath)
    {
        string relativePath = Path.GetRelativePath(parentPath, candidatePath);
        return !Path.IsPathRooted(relativePath)
            && relativePath != ".."
            && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
