namespace FileSentry.Api.Application.Storage;

// Splits the entries of a storage area by the first characters of their names, because a directory
// cannot be read from a position. Generated names begin with random hex digits, so the parts have
// about the same size.
public static class StoragePartitions
{
    public static int ChooseCount(long entryCount, int entriesPerPartition) =>
        entryCount <= entriesPerPartition ? 1
        : entryCount <= 16L * entriesPerPartition ? 16
        : 256;

    // Depends only on the name, so every entry belongs to exactly one part. Part 0 also gets all
    // names that do not begin like a generated one.
    public static int GetIndex(ReadOnlySpan<char> name, int partitionCount)
    {
        int digits = partitionCount switch
        {
            1 => 0,
            16 => 1,
            256 => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(partitionCount))
        };
        if (name.Length < digits)
        {
            return 0;
        }

        int index = 0;
        foreach (char character in name[..digits])
        {
            if (!char.IsAsciiHexDigitLower(character))
            {
                return 0;
            }

            index = (index * 16) + (char.IsAsciiDigit(character) ? character - '0' : character - 'a' + 10);
        }

        return index;
    }
}
