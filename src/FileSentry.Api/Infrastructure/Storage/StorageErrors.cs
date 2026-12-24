namespace FileSentry.Api.Infrastructure.Storage;

// Classifies I/O failures by their native error code: errno on Unix, HRESULT on Windows.
public static class StorageErrors
{
    // EEXIST; ERROR_FILE_EXISTS or ERROR_ALREADY_EXISTS. A move that fails this way did not
    // write to the existing destination.
    public static bool IsDestinationExists(Exception exception) =>
        exception is IOException
        && exception.HResult is 17 or unchecked((int)0x80070050) or unchecked((int)0x800700B7);

    // ENOSPC or EDQUOT; ERROR_HANDLE_DISK_FULL or ERROR_DISK_FULL.
    public static bool IsOutOfSpace(Exception exception) =>
        exception is IOException
        && exception.HResult is 28 or 122 or unchecked((int)0x80070027) or unchecked((int)0x80070070);

    // EPERM, EMLINK, ENOSYS, or EOPNOTSUPP from linking a file the application itself just created.
    public static bool IsHardLinkUnsupported(int error) => error is 1 or 31 or 38 or 95;

    // EISDIR (kernel) or EOPNOTSUPP (filesystem) from creating a file without a name. Everything
    // else, such as a full disk, is a failure of a filesystem that may support them.
    public static bool IsUnnamedFileUnsupported(int error) => error is 21 or 95;
}
