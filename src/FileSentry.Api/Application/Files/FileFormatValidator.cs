using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FileSentry.Api.Application.Files;

public sealed class FileFormatValidator
{
    private const long MaximumRequiredDocxPartSize = 2 * 1024 * 1024;
    private const int MaximumDocxEntryCount = 2048;

    // EINVAL
    private const int InvalidArgument = 22;

    private static readonly byte[] PdfHeader = "%PDF-"u8.ToArray();
    private static readonly byte[] PdfEndMarker = "%%EOF"u8.ToArray();
    private static readonly byte[] PngSignature =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A
    ];
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] JpegEndMarker = [0xFF, 0xD9];
    private static readonly byte[] ZipHeader = [0x50, 0x4B, 0x03, 0x04];

    // Throws the error for the client if the content is not a valid file of the type that its name promises.
    public async Task<SupportedFileFormat> ValidateUploadAsync(
        FileStream stream,
        SupportedFileFormat expectedFormat,
        CancellationToken cancellationToken) =>
        GetValidFormat(expectedFormat, await ValidateAsync(stream, cancellationToken));

    public static string GetMediaType(SupportedFileFormat format) => format switch
    {
        SupportedFileFormat.Pdf => "application/pdf",
        SupportedFileFormat.Png => "image/png",
        SupportedFileFormat.Jpeg => "image/jpeg",
        SupportedFileFormat.Docx =>
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    // Reads the open file, whatever has its name by now, and leaves it open at any position. An error of the disk is
    // thrown as an IOException, because it says nothing about the file.
    public async Task<FileFormatValidationResult> ValidateAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        stream.Position = 0;
        byte[] header = new byte[8];
        int headerLength = await stream.ReadAtLeastAsync(
            header,
            header.Length,
            throwOnEndOfStream: false,
            cancellationToken);
        ReadOnlySpan<byte> availableHeader = header.AsSpan(0, headerLength);

        if (availableHeader.StartsWith(PdfHeader))
        {
            bool hasEndMarker = await HasPdfEndMarkerAsync(stream, cancellationToken);
            return new FileFormatValidationResult(SupportedFileFormat.Pdf, hasEndMarker);
        }

        if (availableHeader.StartsWith(PngSignature))
        {
            return new FileFormatValidationResult(SupportedFileFormat.Png, true);
        }

        if (availableHeader.StartsWith(JpegHeader))
        {
            bool hasEndMarker = await HasExactEndMarkerAsync(
                stream,
                JpegEndMarker,
                cancellationToken);
            return new FileFormatValidationResult(SupportedFileFormat.Jpeg, hasEndMarker);
        }

        if (availableHeader.StartsWith(ZipHeader))
        {
            bool isValidDocx = ValidateDocxPackage(stream, cancellationToken);
            return new FileFormatValidationResult(
                isValidDocx ? SupportedFileFormat.Docx : null,
                isValidDocx,
                IsZipContainer: true);
        }

        return new FileFormatValidationResult(null, false);
    }

    private static SupportedFileFormat GetValidFormat(
        SupportedFileFormat expectedFormat,
        FileFormatValidationResult validation)
    {
        if (!validation.IsStructurallyValid)
        {
            if (expectedFormat == SupportedFileFormat.Docx && validation.IsZipContainer)
            {
                throw new FileIngestionException(
                    StatusCodes.Status400BadRequest,
                    "INVALID_DOCX",
                    "Invalid DOCX package",
                    "The uploaded ZIP content is not a valid Word Open XML document.");
            }

            throw new FileIngestionException(
                StatusCodes.Status400BadRequest,
                "INVALID_FILE_SIGNATURE",
                "Invalid file signature",
                "The uploaded bytes do not form a supported valid file.");
        }

        if (validation.DetectedFormat != expectedFormat)
        {
            throw new FileIngestionException(
                StatusCodes.Status400BadRequest,
                "FILE_TYPE_MISMATCH",
                "File type mismatch",
                "The filename extension does not match the server-detected file type.");
        }

        return expectedFormat;
    }

    private static async Task<bool> HasPdfEndMarkerAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        const int maximumTailLength = 1024;
        int tailLength = (int)Math.Min(stream.Length, maximumTailLength);
        byte[] tail = new byte[tailLength];
        stream.Seek(-tailLength, SeekOrigin.End);
        await stream.ReadExactlyAsync(tail, cancellationToken);

        int markerIndex = tail.AsSpan().LastIndexOf(PdfEndMarker);
        if (markerIndex < 0)
        {
            return false;
        }

        foreach (byte trailingByte in tail.AsSpan(markerIndex + PdfEndMarker.Length))
        {
            if (trailingByte is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> HasExactEndMarkerAsync(
        FileStream stream,
        byte[] endMarker,
        CancellationToken cancellationToken)
    {
        if (stream.Length < endMarker.Length)
        {
            return false;
        }

        byte[] actualEnd = new byte[endMarker.Length];
        stream.Seek(-endMarker.Length, SeekOrigin.End);
        await stream.ReadExactlyAsync(actualEnd, cancellationToken);
        return actualEnd.AsSpan().SequenceEqual(endMarker);
    }

    private static bool ValidateDocxPackage(FileStream stream, CancellationToken cancellationToken)
    {
        try
        {
            // Only for fewer reads. It is not disposed, because that would close the file.
            var buffered = new BufferedStream(stream);
            using var archive = new ZipArchive(buffered, ZipArchiveMode.Read, leaveOpen: true);

            if (archive.Entries.Count is 0 or > MaximumDocxEntryCount
                || archive.Entries.Any(entry => !HasSafePartName(entry.FullName))
                || archive.Entries
                    .GroupBy(entry => entry.FullName, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Count() > 1))
            {
                return false;
            }

            ZipArchiveEntry? contentTypes = archive.GetEntry("[Content_Types].xml");
            ZipArchiveEntry? packageRelationships = archive.GetEntry("_rels/.rels");
            ZipArchiveEntry? document = archive.GetEntry("word/document.xml");
            if (contentTypes is null || packageRelationships is null || document is null)
            {
                return false;
            }

            XDocument? contentTypesXml = LoadBoundedXml(contentTypes);
            XDocument? relationshipsXml = LoadBoundedXml(packageRelationships);
            XDocument? documentXml = LoadBoundedXml(document);
            return contentTypesXml is not null
                && relationshipsXml is not null
                && documentXml is not null
                && HasWordDocumentContentType(contentTypesXml)
                && HasOfficeDocumentRelationship(relationshipsXml)
                && HasWordDocumentRoot(documentXml)
                // Last, because it reads the whole file.
                && ZipStructure.IsConsistent(buffered, MaximumDocxEntryCount, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or XmlException)
        {
            // ZipArchive reports some errors of the disk as invalid data.
            for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
            {
                // Only errors of the operating system have a positive code. A damaged file can send a read in front of
                // its beginning, which is reported as an invalid argument.
                if (cause is IOException { HResult: > 0 and not InvalidArgument })
                {
                    ExceptionDispatchInfo.Throw(cause);
                }
            }

            return false;
        }
    }

    private static XDocument? LoadBoundedXml(ZipArchiveEntry entry)
    {
        if (entry.Length is <= 0 or > MaximumRequiredDocxPartSize)
        {
            return null;
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumRequiredDocxPartSize,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };
        using Stream stream = entry.Open();
        using XmlReader reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static bool HasWordDocumentContentType(XDocument contentTypes)
    {
        XNamespace contentTypesNamespace =
            "http://schemas.openxmlformats.org/package/2006/content-types";
        const string wordDocumentContentType =
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

        return contentTypes.Root?.Name == contentTypesNamespace + "Types"
            && contentTypes.Root
                .Elements(contentTypesNamespace + "Override")
                .Any(element =>
                    string.Equals(
                        element.Attribute("PartName")?.Value,
                        "/word/document.xml",
                        StringComparison.OrdinalIgnoreCase)
                    && string.Equals(
                        element.Attribute("ContentType")?.Value,
                        wordDocumentContentType,
                        StringComparison.Ordinal));
    }

    private static bool HasOfficeDocumentRelationship(XDocument relationships)
    {
        XNamespace relationshipsNamespace =
            "http://schemas.openxmlformats.org/package/2006/relationships";
        string[] officeDocumentRelationshipTypes =
        [
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument",
            "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument"
        ];

        return relationships.Root?.Name == relationshipsNamespace + "Relationships"
            && relationships.Root
                .Elements(relationshipsNamespace + "Relationship")
                .Any(element =>
                    officeDocumentRelationshipTypes.Contains(
                        element.Attribute("Type")?.Value,
                        StringComparer.Ordinal)
                    && !string.Equals(
                        element.Attribute("TargetMode")?.Value,
                        "External",
                        StringComparison.OrdinalIgnoreCase)
                    && string.Equals(
                        element.Attribute("Target")?.Value.TrimStart('/'),
                        "word/document.xml",
                        StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasWordDocumentRoot(XDocument document)
    {
        string[] wordProcessingNamespaces =
        [
            "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
            "http://purl.oclc.org/ooxml/wordprocessingml/main"
        ];

        return document.Root?.Name.LocalName == "document"
            && wordProcessingNamespaces.Contains(
                document.Root.Name.NamespaceName,
                StringComparer.Ordinal);
    }

    private static bool HasSafePartName(string partName)
    {
        if (string.IsNullOrWhiteSpace(partName)
            || partName.StartsWith('/')
            || partName.StartsWith('\\'))
        {
            return false;
        }

        return !partName
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment == "..");
    }
}
