using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using OcrService.Application.Engines;

namespace OcrService.Infrastructure.Engines;

/// <summary>Works around LibreOffice's prefixed OPC content-type import failure
/// (tdf#174364) in conversion bytes only. Original input identity and Tika bytes stay unchanged.</summary>
public static class PresentationConversionInput
{
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string Manifest = "[Content_Types].xml";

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

    private static OcrProcessingException Invalid() => new("invalid_input", "OCR_INVALID_INPUT", false);
}
