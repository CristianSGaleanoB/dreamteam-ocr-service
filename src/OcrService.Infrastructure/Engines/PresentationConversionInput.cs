using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

/// <summary>Works around LibreOffice's prefixed OPC content-type import failure
/// (tdf#174364) in conversion bytes only. Original input identity and Tika bytes stay unchanged.</summary>
public static class PresentationConversionInput
{
    /// <summary>OPC content-type XML namespace normalized only in conversion bytes.</summary>
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    /// <summary>Single package member containing OPC content types.</summary>
    private const string Manifest = "[Content_Types].xml";

    /// <summary>Returns original bytes unless a supported presentation needs the bounded namespace-prefix compatibility repair.</summary>
    /// <param name="input">Original document bytes supplied for processing.</param>
    /// <param name="media">Declared original media identity.</param>
    /// <param name="maximumBytes">Finite file or conversion byte limit.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>The exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    public static byte[] Prepare(byte[] input, string media, int maximumBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (media is not ("application/vnd.openxmlformats-officedocument.presentationml.presentation" or
            "application/vnd.openxmlformats-officedocument.presentationml.slideshow")) return input;
        if (maximumBytes < 1 || input.Length > maximumBytes) throw Invalid();
        try
        {
            XDocument document;
            using (var zip = new ZipArchive(new MemoryStream(input), ZipArchiveMode.Read))
            {
                var entries = zip.Entries.Where(e => e.FullName == Manifest).ToArray();
                if (entries.Length != 1 || entries[0].Length > maximumBytes) throw Invalid();
                using var stream = entries[0].Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maximumBytes
                });
                reader.MoveToContent();
                if (reader.LocalName != "Types" || reader.NamespaceURI != ContentTypes) throw Invalid();
                if (reader.Prefix.Length == 0) return input;
                document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }
            foreach (var element in document.Root!.DescendantsAndSelf())
            {
                cancellationToken.ThrowIfCancellationRequested();
                element.Attributes().Where(a => a.IsNamespaceDeclaration && a.Value == ContentTypes).Remove();
            }
            document.Root.SetAttributeValue("xmlns", ContentTypes);
            using var normalized = new MemoryStream();
            document.Save(normalized, SaveOptions.DisableFormatting);
            if (normalized.Length > maximumBytes) throw Invalid();
            using var output = new MemoryStream();
            output.Write(input);
            output.Position = 0;
            using (var zip = new ZipArchive(output, ZipArchiveMode.Update, true))
            {
                using var manifest = zip.GetEntry(Manifest)!.Open();
                manifest.SetLength(0);
                normalized.Position = 0;
                normalized.CopyTo(manifest);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (output.Length > maximumBytes) throw Invalid();
            return output.ToArray();
        }
        catch (Exception error) when (error is InvalidDataException or IOException or XmlException)
        {
            throw new OcrProcessingException("invalid_input", "OCR_INVALID_INPUT", false, error);
        }
    }

    /// <summary>Creates the stable invalid presentation-input failure.</summary>
    /// <returns>A stable safe processing failure without untrusted response content.</returns>
    private static OcrProcessingException Invalid() => new("invalid_input", "OCR_INVALID_INPUT", false);
}
