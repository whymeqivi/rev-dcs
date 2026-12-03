namespace DocumentControl.Tests.Pdf;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Infrastructure.Pdf;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using iText.Kernel.Pdf.Xobject;
using Microsoft.Extensions.Logging.Abstractions;
using QRCoder;
using Xunit;

public sealed class PdfQrStampBadgeAndEccTests : IDisposable
{
    private readonly string _tempDir;

    public PdfQrStampBadgeAndEccTests()
    {
        _tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dcs_qr_badge_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup races in temp directory
        }
    }

    [Fact]
    public void EccLevelH_IsEnforced_WhenConfiguredH_OrWhenBadgeEnabledEvenIfConfigSaysL()
    {
        const string formattedId = "2000001";
        const string baseUrl = "https://verify.dcs.local";
        const string expectedPayload = "https://verify.dcs.local/v/2000001";

        var optionsDefaultH = new StampOptions
        {
            EccLevel = "H",
            BadgeType = QrBadgeType.None,
            VerificationBaseUrl = baseUrl,
            PositioningMode = StampPositioningMode.GostDefault
        };

        var optionsBadgeOverridesL = new StampOptions
        {
            EccLevel = "L",
            BadgeType = QrBadgeType.TextAndId,
            BadgeText = "DCS",
            VerificationBaseUrl = baseUrl,
            PositioningMode = StampPositioningMode.GostDefault
        };

        var optionsPlainL = new StampOptions
        {
            EccLevel = "L",
            BadgeType = QrBadgeType.None,
            VerificationBaseUrl = baseUrl,
            PositioningMode = StampPositioningMode.GostDefault
        };

        // 1. Verify resolved ECC enum
        Assert.Equal(QRCodeGenerator.ECCLevel.H, PdfQrStampService.ResolveEccLevel(optionsDefaultH));
        Assert.Equal(QRCodeGenerator.ECCLevel.H, PdfQrStampService.ResolveEccLevel(optionsBadgeOverridesL));
        Assert.Equal(QRCodeGenerator.ECCLevel.L, PdfQrStampService.ResolveEccLevel(optionsPlainL));

        // 2. Verify QRCoder format bits (ISO/IEC 18004: H = 0b10, L = 0b01) and higher module density for H
        using var qrDataH = QRCodeGenerator.GenerateQrCode(expectedPayload, PdfQrStampService.ResolveEccLevel(optionsBadgeOverridesL));
        using var qrDataL = QRCodeGenerator.GenerateQrCode(expectedPayload, PdfQrStampService.ResolveEccLevel(optionsPlainL));

        Assert.Equal(0b10, ReadUnmaskedEcFormatBits(qrDataH));
        Assert.Equal(0b01, ReadUnmaskedEcFormatBits(qrDataL));
        Assert.True(qrDataH.ModuleMatrix.Count > qrDataL.ModuleMatrix.Count,
            $"Expected ECC H matrix ({qrDataH.ModuleMatrix.Count}) to have more modules than ECC L ({qrDataL.ModuleMatrix.Count}).");

        byte[] expectedPngH = new PngByteQRCode(qrDataH).GetGraphic(20, drawQuietZones: false);
        byte[] expectedPngL = new PngByteQRCode(qrDataL).GetGraphic(20, drawQuietZones: false);
        Assert.NotEqual(expectedPngL, expectedPngH);

        // 3. End-to-end stamp PDFs and verify the embedded QR XObject in PDF is exact ECC Level H
        //    even when config specifies EccLevel = "L" with BadgeType = TextAndId
        string sourcePdf = CreateMultiPagePdf("source_ecc.pdf", pageCount: 1);
        string outDefaultH = System.IO.Path.Combine(_tempDir, "out_default_h.pdf");
        string outBadgeL = System.IO.Path.Combine(_tempDir, "out_badge_overrides_l.pdf");
        string outPlainL = System.IO.Path.Combine(_tempDir, "out_plain_l.pdf");

        var svcDefaultH = PdfQrStampService.Create(optionsDefaultH, NullLogger<PdfQrStampService>.Instance);
        var svcBadgeL = PdfQrStampService.Create(optionsBadgeOverridesL, NullLogger<PdfQrStampService>.Instance);
        var svcPlainL = PdfQrStampService.Create(optionsPlainL, NullLogger<PdfQrStampService>.Instance);

        Assert.True(svcDefaultH.StampPdf(new QrStampRequest(sourcePdf, outDefaultH, formattedId, "PKG", 1)).IsSuccess);
        Assert.True(svcBadgeL.StampPdf(new QrStampRequest(sourcePdf, outBadgeL, formattedId, "PKG", 1)).IsSuccess);
        Assert.True(svcPlainL.StampPdf(new QrStampRequest(sourcePdf, outPlainL, formattedId, "PKG", 1)).IsSuccess);

        var (bytesDefaultH, widthDefaultH) = ExtractFirstEmbeddedImage(outDefaultH, pageNum: 1);
        var (bytesBadgeL, widthBadgeL) = ExtractFirstEmbeddedImage(outBadgeL, pageNum: 1);
        var (bytesPlainL, widthPlainL) = ExtractFirstEmbeddedImage(outPlainL, pageNum: 1);

        int expectedModulesH = qrDataH.ModuleMatrix.Count - 8; // drawQuietZones: false trims 4-module quiet zone on each side
        int expectedModulesL = qrDataL.ModuleMatrix.Count - 8;

        Assert.Equal(expectedModulesH * 20, widthDefaultH);
        Assert.Equal(expectedModulesH * 20, widthBadgeL);
        Assert.Equal(expectedModulesL * 20, widthPlainL);

        Assert.Equal(bytesDefaultH, bytesBadgeL);
        Assert.NotEqual(bytesPlainL, bytesBadgeL);
    }

    [Fact]
    public void StampPdf_At12Mm_StampsDcsAnd2000001BadgeOnEveryPage()
    {
        string sourcePdf = CreateMultiPagePdf("source_2pages_12mm.pdf", pageCount: 2);
        string destPdf = System.IO.Path.Combine(_tempDir, "stamped_2pages_12mm.pdf");

        var options = new StampOptions
        {
            BadgeType = QrBadgeType.TextAndId,
            BadgeText = "DCS",
            QrSizeMm = 12.0f,
            MinQrSizeMm = 12.0f,
            EccLevel = "H",
            PositioningMode = StampPositioningMode.GostDefault,
            TargetPages = StampTargetPages.All
        };

        var service = PdfQrStampService.Create(options, NullLogger<PdfQrStampService>.Instance);
        var result = service.StampPdf(new QrStampRequest(
            SourceFilePath: sourcePdf,
            DestinationFilePath: destPdf,
            FormattedId: "2000001",
            PackageName: "TestPkg",
            SequenceNumber: 2000001));

        Assert.True(result.IsSuccess, result.Error);
        Assert.True(File.Exists(destPdf));

        using var reader = new PdfReader(destPdf);
        using var pdfDoc = new PdfDocument(reader);
        Assert.Equal(2, pdfDoc.GetNumberOfPages());

        for (int pageNum = 1; pageNum <= 2; pageNum++)
        {
            string pageText = PdfTextExtractor.GetTextFromPage(pdfDoc.GetPage(pageNum));
            Assert.Contains("DCS", pageText);
            Assert.Contains("2000001", pageText);
        }
    }

    [Fact]
    public void StampPdf_BadgeGeometry_Centers7DigitIdWithQuietHaloAndSafeBorderMargins()
    {
        string sourcePdf = CreateMultiPagePdf("source_geometry.pdf", pageCount: 1);
        string destPdf = System.IO.Path.Combine(_tempDir, "stamped_geometry.pdf");

        var options = new StampOptions
        {
            BadgeType = QrBadgeType.TextAndId,
            BadgeText = "DCS",
            QrSizeMm = 12.0f,
            MinQrSizeMm = 12.0f,
            PositioningMode = StampPositioningMode.Manual,
            ManualA4X = 100f,
            ManualA4Y = 100f
        };

        var service = PdfQrStampService.Create(options, NullLogger<PdfQrStampService>.Instance);
        var result = service.StampPdf(new QrStampRequest(sourcePdf, destPdf, "2000001", "TestPkg", 2000001));
        Assert.True(result.IsSuccess, result.Error);

        using var reader = new PdfReader(destPdf);
        using var pdfDoc = new PdfDocument(reader);
        var page = pdfDoc.GetPage(1);

        var formXObject = FindStampFormXObject(page);
        Assert.NotNull(formXObject);

        var bbox = formXObject!.GetBBox().ToRectangle();
        float formCenterX = bbox.GetWidth() / 2f;
        float formCenterY = bbox.GetHeight() / 2f;

        var inspector = new FormBadgeInspector();
        var processor = new PdfCanvasProcessor(inspector);
        processor.ProcessContent(formXObject.GetPdfObject().GetBytes(), formXObject.GetResources());

        // Must have both lines rendered inside the form
        Assert.Equal(2, inspector.TextChunks.Count);
        Assert.Equal("DCS", inspector.TextChunks[0].Text);
        Assert.Equal("2000001", inspector.TextChunks[1].Text);

        // Must have stroked badge border and larger filled white quiet halo
        Assert.NotNull(inspector.StrokedBadgeBounds);
        Assert.NotNull(inspector.QuietHaloBounds);

        var badgeRect = inspector.StrokedBadgeBounds!;
        var haloRect = inspector.QuietHaloBounds!;

        Assert.True(haloRect.GetLeft() < badgeRect.GetLeft() - 0.5f);
        Assert.True(haloRect.GetRight() > badgeRect.GetRight() + 0.5f);
        Assert.True(haloRect.GetBottom() < badgeRect.GetBottom() - 0.5f);
        Assert.True(haloRect.GetTop() > badgeRect.GetTop() + 0.5f);

        // Each line is horizontally centered and stays safely inside [badgeLeft, badgeRight] without touching borders
        foreach (var chunk in inspector.TextChunks)
        {
            float chunkCenterX = (chunk.Left + chunk.Right) / 2f;
            Assert.InRange(Math.Abs(chunkCenterX - formCenterX), 0f, 0.35f);
            Assert.True(chunk.Left > badgeRect.GetLeft() + 0.5f,
                $"Line '{chunk.Text}' left ({chunk.Left:F2}) is too close to badge left border ({badgeRect.GetLeft():F2}).");
            Assert.True(chunk.Right < badgeRect.GetRight() - 0.5f,
                $"Line '{chunk.Text}' right ({chunk.Right:F2}) is too close to badge right border ({badgeRect.GetRight():F2}).");
        }

        // Combined 2-line block is vertically centered around formCenterY and stays inside [badgeBottom, badgeTop]
        float blockTop = inspector.TextChunks.Max(c => c.Top);
        float blockBottom = inspector.TextChunks.Min(c => c.Bottom);
        float blockCenterY = (blockTop + blockBottom) / 2f;

        Assert.InRange(Math.Abs(blockCenterY - formCenterY), 0f, 0.45f);
        Assert.True(blockTop < badgeRect.GetTop() - 0.5f,
            $"Text top ({blockTop:F2}) is too close to badge top border ({badgeRect.GetTop():F2}).");
        Assert.True(blockBottom > badgeRect.GetBottom() + 0.5f,
            $"Text bottom ({blockBottom:F2}) is too close to badge bottom border ({badgeRect.GetBottom():F2}).");
    }

    [Fact]
    public void StampPdf_SmartDetectShrunkAnd10DigitId_AutoScalesAndKeepsBadgeOnAllPages()
    {
        string sourcePdf = CreateClutteredTwoPagePdf("source_smartdetect_cluttered.pdf");
        string destPdf = System.IO.Path.Combine(_tempDir, "stamped_smartdetect_cluttered.pdf");

        var options = new StampOptions
        {
            BadgeType = QrBadgeType.TextAndId,
            BadgeText = "DCS",
            MaxQrSizeMm = 20.0f,
            MinQrSizeMm = 12.0f,
            PositioningMode = StampPositioningMode.SmartDetect,
            TargetPages = StampTargetPages.All
        };

        var service = PdfQrStampService.Create(options, NullLogger<PdfQrStampService>.Instance);
        var result = service.StampPdf(new QrStampRequest(sourcePdf, destPdf, "2000000001", "TestPkg", 2000000001));
        Assert.True(result.IsSuccess, result.Error);

        using var reader = new PdfReader(destPdf);
        using var pdfDoc = new PdfDocument(reader);
        Assert.Equal(2, pdfDoc.GetNumberOfPages());

        for (int pageNum = 1; pageNum <= 2; pageNum++)
        {
            var page = pdfDoc.GetPage(pageNum);
            string pageText = PdfTextExtractor.GetTextFromPage(page);
            Assert.Contains("DCS", pageText);
            Assert.Contains("2000000001", pageText);

            var formXObject = FindStampFormXObject(page);
            Assert.NotNull(formXObject);

            var inspector = new FormBadgeInspector();
            new PdfCanvasProcessor(inspector).ProcessContent(
                formXObject!.GetPdfObject().GetBytes(),
                formXObject.GetResources());

            var badgeRect = inspector.StrokedBadgeBounds!;
            foreach (var chunk in inspector.TextChunks)
            {
                Assert.True(chunk.Left > badgeRect.GetLeft() + 0.4f);
                Assert.True(chunk.Right < badgeRect.GetRight() - 0.4f);
            }
        }
    }

    [Theory]
    [InlineData(QrBadgeType.IdOnly, "#2000001")]
    [InlineData(QrBadgeType.TextOnly, "DCS")]
    public void StampPdf_SingleLineBadges_At12Mm_RenderAndCenterProperly(QrBadgeType badgeType, string expectedText)
    {
        string sourcePdf = CreateMultiPagePdf($"source_single_{badgeType}.pdf", pageCount: 1);
        string destPdf = System.IO.Path.Combine(_tempDir, $"stamped_single_{badgeType}.pdf");

        var options = new StampOptions
        {
            BadgeType = badgeType,
            BadgeText = "DCS",
            QrSizeMm = 12.0f,
            MinQrSizeMm = 12.0f,
            PositioningMode = StampPositioningMode.GostDefault
        };

        var service = PdfQrStampService.Create(options, NullLogger<PdfQrStampService>.Instance);
        var result = service.StampPdf(new QrStampRequest(sourcePdf, destPdf, "2000001", "TestPkg", 2000001));
        Assert.True(result.IsSuccess, result.Error);

        using var reader = new PdfReader(destPdf);
        using var pdfDoc = new PdfDocument(reader);
        var page = pdfDoc.GetPage(1);

        string extracted = PdfTextExtractor.GetTextFromPage(page);
        Assert.Contains(expectedText, extracted);

        var formXObject = FindStampFormXObject(page)!;
        var bbox = formXObject.GetBBox().ToRectangle();
        var inspector = new FormBadgeInspector();
        new PdfCanvasProcessor(inspector).ProcessContent(formXObject.GetPdfObject().GetBytes(), formXObject.GetResources());

        Assert.Single(inspector.TextChunks);
        var chunk = inspector.TextChunks[0];
        Assert.InRange(Math.Abs(((chunk.Left + chunk.Right) / 2f) - (bbox.GetWidth() / 2f)), 0f, 0.35f);
        Assert.InRange(Math.Abs(((chunk.Top + chunk.Bottom) / 2f) - (bbox.GetHeight() / 2f)), 0f, 0.45f);
    }

    private string CreateMultiPagePdf(string fileName, int pageCount)
    {
        string fullPath = System.IO.Path.Combine(_tempDir, fileName);
        using var writer = new PdfWriter(fullPath);
        using var pdf = new PdfDocument(writer);
        for (int i = 1; i <= pageCount; i++)
        {
            var page = pdf.AddNewPage(PageSize.A4);
            var canvas = new PdfCanvas(page);
            canvas.BeginText();
            canvas.SetFontAndSize(iText.Kernel.Font.PdfFontFactory.CreateFont(iText.IO.Font.Constants.StandardFonts.HELVETICA), 12f);
            canvas.MoveText(50, 780);
            canvas.ShowText($"Drawing Sheet {i}");
            canvas.EndText();
        }
        return fullPath;
    }

    private string CreateClutteredTwoPagePdf(string fileName)
    {
        string fullPath = System.IO.Path.Combine(_tempDir, fileName);
        using var writer = new PdfWriter(fullPath);
        using var pdf = new PdfDocument(writer);

        // Page 1: clean sheet
        var p1 = pdf.AddNewPage(PageSize.A4);
        var c1 = new PdfCanvas(p1);
        c1.BeginText();
        c1.SetFontAndSize(iText.Kernel.Font.PdfFontFactory.CreateFont(iText.IO.Font.Constants.StandardFonts.HELVETICA), 12f);
        c1.MoveText(50, 780);
        c1.ShowText("Sheet 1");
        c1.EndText();

        // Page 2: GOST frame + Form 2 stamp + dense horizontal table lines leaving only ~13mm clearance above stamp
        float ptPerMm = 72f / 25.4f;
        var p2 = pdf.AddNewPage(PageSize.A4);
        var c2 = new PdfCanvas(p2);
        float w = PageSize.A4.GetWidth();
        float h = PageSize.A4.GetHeight();
        float rightFrame = w - (5f * ptPerMm);
        float bottomFrame = 5f * ptPerMm;
        float stampTop = bottomFrame + (40f * ptPerMm);

        c2.Rectangle(20f * ptPerMm, bottomFrame, rightFrame - (20f * ptPerMm), h - (10f * ptPerMm));
        c2.MoveTo(rightFrame - (185f * ptPerMm), stampTop);
        c2.LineTo(rightFrame, stampTop);
        // Obstacle line 14.5mm above stampTop -> forces SmartDetect down from 20mm to <= 13mm
        float obstacleY = stampTop + (14.5f * ptPerMm);
        c2.MoveTo(20f * ptPerMm, obstacleY);
        c2.LineTo(rightFrame, obstacleY);
        c2.Stroke();

        return fullPath;
    }

    private static int ReadUnmaskedEcFormatBits(QRCodeData qrData)
    {
        var m = qrData.ModuleMatrix;
        int quietZone = 0;
        while (quietZone < m.Count && !m[quietZone][quietZone])
        {
            quietZone++;
        }

        // Format information bits 14 (MSB) and 13 (LSB) sit at row (quietZone + 8), cols (quietZone + 0..1).
        // ISO/IEC 18004 format mask 101010000010010 has top two bits 1, 0.
        int bit14 = (m[quietZone + 8][quietZone + 0] ? 1 : 0) ^ 1;
        int bit13 = (m[quietZone + 8][quietZone + 1] ? 1 : 0) ^ 0;
        return (bit14 << 1) | bit13;
    }

    private static (byte[] Bytes, int Width) ExtractFirstEmbeddedImage(string pdfPath, int pageNum)
    {
        using var reader = new PdfReader(pdfPath);
        using var pdf = new PdfDocument(reader);
        var listener = new ImageExtractorListener();
        new PdfCanvasProcessor(listener).ProcessPageContent(pdf.GetPage(pageNum));
        Assert.NotEmpty(listener.Images);
        return listener.Images[0];
    }

    private static PdfFormXObject? FindStampFormXObject(PdfPage page)
    {
        var xObjects = page.GetResources().GetResource(PdfName.XObject);
        if (xObjects == null)
            return null;

        foreach (var name in xObjects.KeySet())
        {
            var stream = xObjects.GetAsStream(name);
            if (stream != null && PdfName.Form.Equals(stream.GetAsName(PdfName.Subtype)))
            {
                return new PdfFormXObject(stream);
            }
        }

        return null;
    }

    private sealed class ImageExtractorListener : IEventListener
    {
        public List<(byte[] Bytes, int Width)> Images { get; } = new();

        public void EventOccurred(IEventData data, EventType type)
        {
            if (type == EventType.RENDER_IMAGE && data is ImageRenderInfo iri)
            {
                var img = iri.GetImage();
                var bytes = img?.GetImageBytes(decoded: true);
                if (img != null && bytes != null && bytes.Length > 0)
                {
                    Images.Add((bytes, (int)img.GetWidth()));
                }
            }
        }

        public ICollection<EventType> GetSupportedEvents() => new[] { EventType.RENDER_IMAGE };
    }

    private sealed record TextChunkBounds(string Text, float Left, float Right, float Bottom, float Top);

    private sealed class FormBadgeInspector : IEventListener
    {
        public List<TextChunkBounds> TextChunks { get; } = new();
        public Rectangle? StrokedBadgeBounds { get; private set; }
        public Rectangle? QuietHaloBounds { get; private set; }

        public void EventOccurred(IEventData data, EventType type)
        {
            if (type == EventType.RENDER_TEXT && data is TextRenderInfo tri)
            {
                string text = tri.GetText();
                if (string.IsNullOrWhiteSpace(text))
                    return;

                var baseline = tri.GetBaseline();
                var ascent = tri.GetAscentLine();
                float left = baseline.GetStartPoint().Get(0);
                float right = baseline.GetEndPoint().Get(0);
                float bottom = baseline.GetStartPoint().Get(1);
                float top = ascent.GetEndPoint().Get(1);

                TextChunks.Add(new TextChunkBounds(text, left, right, bottom, top));
            }
            else if (type == EventType.RENDER_PATH && data is PathRenderInfo pri)
            {
                var rect = ComputePathBounds(pri.GetPath());
                if (rect == null)
                    return;

                if ((pri.GetOperation() & PathRenderInfo.STROKE) != 0)
                {
                    StrokedBadgeBounds = rect;
                }
                else if ((pri.GetOperation() & PathRenderInfo.FILL) != 0 && rect.GetWidth() < 30f)
                {
                    // Full stamp background at 12mm is ~34pt; quiet halo around badge is ~10-12pt
                    QuietHaloBounds = rect;
                }
            }
        }

        public ICollection<EventType> GetSupportedEvents() =>
            new[] { EventType.RENDER_TEXT, EventType.RENDER_PATH };

        private static Rectangle? ComputePathBounds(iText.Kernel.Geom.Path path)
        {
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            bool any = false;

            foreach (var sub in path.GetSubpaths())
            {
                foreach (var seg in sub.GetSegments())
                {
                    foreach (var pt in seg.GetBasePoints())
                    {
                        any = true;
                        float x = (float)pt.GetX();
                        float y = (float)pt.GetY();
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            return any ? new Rectangle(minX, minY, maxX - minX, maxY - minY) : null;
        }
    }
}
