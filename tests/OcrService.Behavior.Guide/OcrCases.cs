using OcrService.Application.Engines;

namespace OcrService.Behavior.Guide;

internal enum ArchiveExpectation
{
    Pdf,
    None,
}

// One baseline case: input bytes (checked by hash), options and observable result.
// Assertions mirror the Paperless tests named in ocr-baseline.md, nothing stronger.
internal sealed record OcrCase(
    string Id,
    string Fixture,
    string Sha256,
    string MimeType,
    ArchiveExpectation Archive,
    OcrOptions? Options = null,
    string[]? TextInOrder = null,
    string[]? TextAbsent = null,
    bool EmptyText = false,
    bool NonEmptyText = false,
    StringComparison Comparison = StringComparison.OrdinalIgnoreCase,
    Func<string, bool>? TextMatches = null);

// OCR-01..05 live in OcrBehaviorTests; OCR-35 and OCR-36 in OcrFailureTests.
internal static class OcrCases
{
    private const string SimpleDigital = "1093cf6e32adbd16b06969df09215d42c4a3a8938cc18b39455953f08d1ff2ab";
    private const string MultiPageDigital = "550d1bae0f746d4f7c6be07054eb20cc2f11988a58ef64ceae45e98f85e92a5b";
    private const string MultiPageImages = "706124ecde3c31616992fa979caed17a726b1c9ccdba70e82a4ff796cea97ccf";
    private const string MultiPageMixed = "c497eb4a873d4626184de2b1e57cad1f850e4d37f39c75d2c7fcea9944ff597f";
    private const string SinglePageMixed = "44b4cbb340fe6e92705eba053b000553d07b849bb7659b04e9283fbc119d1a09";
    private const string WithForm = "f1ba6b7ff8548214a75adec228f5468a14fe187f445bc0b9485cbf1c35b15915";

    private static readonly string[] Pages123 = ["page 1", "page 2", "page 3"];
    private static readonly string[] TestDocument = ["this is a test document."];
    private static readonly string[] FormText = ["Please enter your name in here:", "This is a PDF document with a form."];

    public static IReadOnlyList<OcrCase> All { get; } =
    [
        // Images: one case per supported raster format.
        new("OCR-06", "simple-alpha.png", "31173012d0ebd0a4ff0be1e909f27aa6a57619f52ae9f7c0366b2ddb4c37f188", "image/png",
            ArchiveExpectation.Pdf, TextInOrder: TestDocument),
        new("OCR-07", "simple-no-dpi.png", "9203f9ec9274506fb8d968f5d148f916ec3528ef5434a883ec01d2bae69c1d6d", "image/png",
            ArchiveExpectation.Pdf, new OcrOptions(ImageDpi: 72), TextInOrder: TestDocument),
        new("OCR-08", "simple.bmp", "a59b69147cfbefc3277367f9a042e5874397c7dbb041c132314ad7746669a032", "image/bmp",
            ArchiveExpectation.Pdf, TextInOrder: TestDocument),
        new("OCR-09", "simple.jpg", "d1817f99387192201d1a7a348a2154ab33df6a5983074e5df87ade807cdee347", "image/jpeg",
            ArchiveExpectation.Pdf, TextInOrder: TestDocument),
        new("OCR-10", "simple.tif", "cb6d6c6dfadf7c268aebde1d10e38dc8f75603f704f81219c3e39ab46ad6b3c3", "image/tiff",
            ArchiveExpectation.Pdf, TextInOrder: TestDocument),
        new("OCR-11", "simple.heic", "3844815329138f11890aacd6bab5a1ac3064d5a60448fd79aab9244d0a9bd2aa", "image/heic",
            ArchiveExpectation.Pdf, TextInOrder: ["pizza"]),
        new("OCR-12", "simple.gif", "20924e683a3e267281a638d525007c819f656b9d36ac92b559548eff62a281d4", "image/gif",
            ArchiveExpectation.Pdf, new OcrOptions(ImageDpi: 200), TextInOrder: TestDocument),
        new("OCR-13", "document.webp", "318270e2f26caa67b2261c738189eff48f350176d018c82a81e20fb549543f56", "image/webp",
            ArchiveExpectation.Pdf, new OcrOptions(ImageDpi: 72),
            TextMatches: text => System.Text.RegularExpressions.Regex.IsMatch(
                text.ToLowerInvariant(), @"this is a ?webp document, created 11/14/2022\.")),
        new("OCR-14", "multi-page-images.tiff", "895b618159ea9a5a9de110e40fc3e977dc30f861b57a088aa3b8a7b107e31ba5", "image/tiff",
            ArchiveExpectation.Pdf, TextInOrder: Pages123),
        new("OCR-15", "multi-page-images-alpha.tiff", "2e91ef4b3152e8cb93ec99993c60b1c0dd0a391d5bc693bd64b3cdb5a44c6015", "image/tiff",
            ArchiveExpectation.Pdf, TextInOrder: Pages123),
        new("OCR-16", "multi-page-images-alpha-rgb.tiff", "4fd0506804250310afffbe92eadb0ee9216a224118ebc44f30305f3cedddc6e0", "image/tiff",
            ArchiveExpectation.Pdf, TextInOrder: Pages123),

        // Digital PDFs (text layer) and the archive switch.
        new("OCR-17", "multi-page-digital.pdf", MultiPageDigital, "application/pdf",
            ArchiveExpectation.Pdf, TextInOrder: Pages123),
        new("OCR-18", "multi-page-digital.pdf", MultiPageDigital, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Auto, Pages: 2), TextInOrder: Pages123),
        new("OCR-19", "multi-page-digital.pdf", MultiPageDigital, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Redo, Pages: 2), TextInOrder: Pages123),
        new("OCR-20", "multi-page-digital.pdf", MultiPageDigital, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Force, Pages: 2), TextInOrder: Pages123),
        new("OCR-21", "multi-page-digital.pdf", MultiPageDigital, "application/pdf",
            ArchiveExpectation.None, new OcrOptions(ProduceArchive: false), TextInOrder: Pages123),
        new("OCR-22", "simple-digital.pdf", SimpleDigital, "application/pdf",
            ArchiveExpectation.Pdf, TextInOrder: ["This is a test document."]),
        new("OCR-23", "simple-digital.pdf", SimpleDigital, "application/pdf",
            ArchiveExpectation.None, new OcrOptions(ProduceArchive: false), NonEmptyText: true),

        // Scanned PDFs: page limits and modes.
        new("OCR-24", "multi-page-images.pdf", MultiPageImages, "application/pdf",
            ArchiveExpectation.None, new OcrOptions(ProduceArchive: false), TextInOrder: Pages123),
        new("OCR-25", "multi-page-images.pdf", MultiPageImages, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Redo, Pages: 2),
            TextInOrder: ["page 1", "page 2"], TextAbsent: ["page 3"]),
        new("OCR-26", "multi-page-images.pdf", MultiPageImages, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Force, Pages: 1),
            TextInOrder: ["page 1"], TextAbsent: ["page 2", "page 3"]),

        // PDFs with forms, signatures and encryption.
        new("OCR-27", "with-form.pdf", WithForm, "application/pdf",
            ArchiveExpectation.Pdf, TextInOrder: FormText, Comparison: StringComparison.Ordinal),
        new("OCR-28", "with-form.pdf", WithForm, "application/pdf",
            ArchiveExpectation.None, new OcrOptions(OcrMode.Redo, ProduceArchive: false),
            TextInOrder: FormText, Comparison: StringComparison.Ordinal),
        new("OCR-29", "with-form.pdf", WithForm, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Force), TextInOrder: FormText, Comparison: StringComparison.Ordinal),
        new("OCR-30", "signed.pdf", "25b0e97efe3389b540e873b678b20be24488ebab5b76c72f368884d99cedf6cc", "application/pdf",
            ArchiveExpectation.None,
            TextInOrder:
            [
                "This is a digitally signed PDF, created with Acrobat Pro for the Paperless project to enable",
                "automated testing of signed/encrypted PDFs",
            ],
            Comparison: StringComparison.Ordinal),
        new("OCR-31", "encrypted.pdf", "98776ae4380390c942c5a9a5958bc37ad01ce3cfefc9d6d33f2ec557934f929a", "application/pdf",
            ArchiveExpectation.None, EmptyText: true),

        // Mixed PDFs, rotation and right-to-left text.
        new("OCR-32", "multi-page-mixed.pdf", MultiPageMixed, "application/pdf",
            ArchiveExpectation.Pdf, TextInOrder: ["page 1", "page 2", "page 3", "page 4", "page 5", "page 6"]),
        new("OCR-33", "multi-page-mixed.pdf", MultiPageMixed, "application/pdf",
            ArchiveExpectation.None, new OcrOptions(ProduceArchive: false), TextInOrder: ["page 4", "page 5", "page 6"]),
        new("OCR-34", "single-page-mixed.pdf", SinglePageMixed, "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Redo),
            TextInOrder:
            [
                "this is some normal text, present on page 1 of the document.",
                "this is some text, but in an image, also on page 1.",
                "this is further text on page 1.",
            ]),
        new("OCR-37", "rotated.pdf", "c136c787e142edd3003fcb99c0a298b914a21e58ddca3be69983af6e836d4395", "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Auto, Rotate: true),
            TextInOrder:
            [
                "This is the text that appears on the first page. It’s a lot of text.",
                "Even if the pages are rotated, OCRmyPDF still gets the job done.",
                "This is a really weird file with lots of nonsense text.",
                "If you read this, it’s your own fault. Also check your screen orientation.",
            ],
            Comparison: StringComparison.Ordinal),
        new("OCR-38", "rtl-test.pdf", "57560ca0fbc9a6cff0bc94d68418653f207334b3815c13995b021824f801e687", "application/pdf",
            ArchiveExpectation.Pdf, new OcrOptions(OcrMode.Off), TextMatches: ArabicTextLayerPreserved),
    ];

    public static OcrCase ById(string id) => All.Single(c => c.Id == id);

    public static TheoryData<string> Ids()
    {
        var data = new TheoryData<string>();
        foreach (var c in All)
        {
            data.Add(c.Id);
        }

        return data;
    }

    // Bidi controls and spaces are not part of the baseline: normalize them as the Paperless test does.
    private static bool ArabicTextLayerPreserved(string text)
    {
        var normalized = new string(text.Normalize(System.Text.NormalizationForm.FormKC)
            .Where(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.Format
                && !char.IsWhiteSpace(ch))
            .ToArray());
        return normalized.Contains("ةرازو", StringComparison.Ordinal)
            && new[] { "ةیلخادلا", "الاخليد", "ةيلخادال" }.Any(token => normalized.Contains(token, StringComparison.Ordinal));
    }
}
