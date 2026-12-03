namespace DocumentControl.Infrastructure.Pdf;

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using iText.IO.Font;
using iText.IO.Font.Constants;
using iText.IO.Image;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using iText.Kernel.Pdf.Xobject;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QRCoder;

/// <summary>
/// Сервис генерации и нанесения QR-кода на чертежи в формате PDF с адаптивным подбором размера,
/// автоопределением штампа по ГОСТ и нормализацией ориентации повернутых листов.
/// </summary>
public sealed class PdfQrStampService : IPdfQrStampService
{
    private const float PointsPerMm = 72f / 25.4f; // ~2.83465 pt/mm
    private readonly IOptionsMonitor<StampOptions> _optionsMonitor;
    private readonly ILogger<PdfQrStampService> _logger;

    public PdfQrStampService(
        IOptionsMonitor<StampOptions> optionsMonitor,
        ILogger<PdfQrStampService> logger)
    {
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ВАЖНО: у класса должен быть ровно ОДИН публичный конструктор.
    // Два конструктора с одинаковым числом разрешимых параметров (IOptions<T> и IOptionsMonitor<T>)
    // приводят к "Unable to activate type ... constructors are ambiguous" при старте Web/Worker.
    // Для тестов/статических настроек используйте фабрику Create(StampOptions, ILogger).
    public static PdfQrStampService Create(StampOptions options, ILogger<PdfQrStampService> logger)
        => new(new StaticOptionsMonitor<StampOptions>(options ?? new StampOptions()), logger);

    private StampOptions Options => _optionsMonitor.CurrentValue;

    private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public StaticOptionsMonitor(T currentValue) => CurrentValue = currentValue;
        public T CurrentValue { get; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    public Result StampPdf(QrStampRequest request)
    {
        if (!File.Exists(request.SourceFilePath))
            return Result.Failure($"Исходный файл PDF не найден: {request.SourceFilePath}");

        try
        {
            var options = Options;

            // 1. Формирование содержимого QR-кода с поддержкой внешнего базового URL верификации
            string payload;
            if (!string.IsNullOrWhiteSpace(options.VerificationBaseUrl))
            {
                string baseUrl = options.VerificationBaseUrl.Trim().TrimEnd('/');
                if (!baseUrl.EndsWith("/v", StringComparison.OrdinalIgnoreCase))
                {
                    baseUrl += "/v";
                }
                payload = $"{baseUrl}/{request.FormattedId}";
            }
            else
            {
                payload = request.FormattedId;
            }

            // 2. Подготовка целевой директории
            string? targetDir = Path.GetDirectoryName(request.DestinationFilePath);
            if (!string.IsNullOrWhiteSpace(targetDir))
                Directory.CreateDirectory(targetDir);

            // 3. Наложение QR-кода на страницы PDF с адаптивным размером
            ApplyQrToPdf(request.SourceFilePath, request.DestinationFilePath, payload, request.FormattedId);

            _logger.LogInformation("QR-код успешно нанесён на PDF: {File} [#{FormattedId}] Payload={Payload}",
                request.DestinationFilePath, request.FormattedId, payload);

            return Result.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка при нанесении QR-кода на PDF: {File}", request.SourceFilePath);

            string msg = ex.Message;
            if (msg.Contains("file pointer", StringComparison.OrdinalIgnoreCase))
            {
                var match = System.Text.RegularExpressions.Regex.Match(msg, @"file pointer\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                string offsetStr = match.Success ? $" (смещение {match.Groups[1].Value})" : "";
                return Result.Failure($"Структура PDF-файла повреждена или файл не был дописан до конца{offsetStr}. Пересохраните документ и повторите попытку.");
            }

            if (ex is iText.Kernel.Exceptions.PdfException || ex is iText.IO.Exceptions.IOException)
            {
                return Result.Failure($"Ошибка чтения структуры PDF ({ex.Message}). Возможно, документ повреждён или заблокирован.");
            }

            return Result.Failure($"Ошибка нанесения QR-кода: {ex.Message}");
        }
    }

    private void ApplyQrToPdf(string inputPdf, string outputPdf, string payload, string formattedId)
    {
        var options = Options;
        var qrCache = new Dictionary<float, byte[]>();

        byte[] GetOrCreateQr(float sizeMm)
        {
            if (!qrCache.TryGetValue(sizeMm, out var bytes))
            {
                bytes = GenerateQrImage(payload, sizeMm);
                qrCache[sizeMm] = bytes;
            }
            return bytes;
        }

        using var reader = new PdfReader(inputPdf);
        using var writer = new PdfWriter(outputPdf);
        using var pdfDoc = new PdfDocument(reader, writer);

        int totalPages = pdfDoc.GetNumberOfPages();

        for (int pageNum = 1; pageNum <= totalPages; pageNum++)
        {
            if (!Options.IsPageTargeted(pageNum, totalPages))
            {
                _logger.LogDebug("Страница {PageNumber}/{TotalPages}: пропущена (настройка TargetPages)", pageNum, totalPages);
                continue;
            }

            var page = pdfDoc.GetPage(pageNum);
            var pageBox = page.GetCropBox() ?? page.GetMediaBox() ?? page.GetPageSize();
            int rotation = page.GetRotation();
            float rawW = pageBox.GetWidth();
            float rawH = pageBox.GetHeight();
            float originX = pageBox.GetLeft();
            float originY = pageBox.GetBottom();

            // Расчёт оптимального размещения с учётом поворота, начала координат и адаптивного уменьшения размера
            var placement = CalculatePlacement(page, pageBox, rotation, pageNum);

            byte[] qrBytes = GetOrCreateQr(placement.SizeMm);
            var imageData = ImageDataFactory.Create(qrBytes);

            // Создаём FormXObject для штампа с размером placement.SizePt x placement.SizePt
            var form = new PdfFormXObject(new iText.Kernel.Geom.Rectangle(0, 0, placement.SizePt, placement.SizePt));
            var formCanvas = new PdfCanvas(form, pdfDoc);

            // 1. Белая подложка под QR-код
            formCanvas.SaveState();
            formCanvas.SetFillColor(iText.Kernel.Colors.ColorConstants.WHITE);
            formCanvas.Rectangle(0, 0, placement.SizePt, placement.SizePt);
            formCanvas.Fill();
            formCanvas.RestoreState();

            // 2. Растровое изображение QR-кода с небольшим внутренним отступом
            float paddingPt = placement.SizePt * 0.05f;
            float qrInnerSize = placement.SizePt - (2f * paddingPt);
            formCanvas.AddImageWithTransformationMatrix(imageData, qrInnerSize, 0, 0, qrInnerSize, paddingPt, paddingPt, false);

            // 3. Центральная векторная плашка (бейдж)
            if (options.BadgeType != QrBadgeType.None && placement.SizeMm >= 8.0f)
            {
                string badgeText = options.BadgeType switch
                {
                    QrBadgeType.IdOnly    => $"#{formattedId}",
                    QrBadgeType.TextOnly  => options.BadgeText,
                    QrBadgeType.TextAndId => string.IsNullOrWhiteSpace(options.BadgeText)
                        ? formattedId
                        : $"{options.BadgeText}\n{formattedId}",
                    _                     => string.Empty
                };

                string[] lines = badgeText
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                if (lines.Length > 0)
                {
                    float centerX = placement.SizePt / 2f;
                    float centerY = placement.SizePt / 2f;

                    // Площадь плашки <= 7% площади QR-кода (ECC H восстанавливает до 30%)
                    float logoW = lines.Length > 1 ? qrInnerSize * 0.30f : qrInnerSize * 0.28f;
                    float logoH = lines.Length > 1 ? qrInnerSize * 0.22f : qrInnerSize * 0.20f;
                    float logoX = centerX - (logoW / 2f);
                    float logoY = centerY - (logoH / 2f);
                    float radius = logoH * 0.24f;

                    // Белый защитный ореол (quiet halo), чтобы тёмные модули QR не сливались с рамкой плашки
                    float halo = Math.Max(0.8f, qrInnerSize * 0.018f);
                    formCanvas.SaveState();
                    formCanvas.SetFillColor(iText.Kernel.Colors.ColorConstants.WHITE);
                    formCanvas.RoundRectangle(
                        logoX - halo,
                        logoY - halo,
                        logoW + (2f * halo),
                        logoH + (2f * halo),
                        radius + (halo * 0.8f));
                    formCanvas.Fill();
                    formCanvas.RestoreState();

                    // Скруглённая плашка с белой заливкой и чётким чёрным контуром
                    float lineWidth = Math.Max(0.65f, logoH / 20f);
                    formCanvas.SaveState();
                    formCanvas.SetFillColor(iText.Kernel.Colors.ColorConstants.WHITE);
                    formCanvas.SetStrokeColor(iText.Kernel.Colors.ColorConstants.BLACK);
                    formCanvas.SetLineWidth(lineWidth);
                    formCanvas.RoundRectangle(logoX, logoY, logoW, logoH, radius);
                    formCanvas.FillStroke();
                    formCanvas.RestoreState();

                    // Прямая векторная отрисовка строк по точным метрикам глифов с авто-масштабированием под 7+ значные ID
                    var font = GetBadgeFont();
                    float fontSize = lines.Length > 1 ? logoH * 0.34f : logoH * 0.44f;

                    float maxLineWidth = lines.Max(l => font.GetWidth(l, fontSize));
                    float maxAllowedWidth = logoW * 0.82f;
                    if (maxLineWidth > maxAllowedWidth && maxLineWidth > 0f)
                    {
                        fontSize *= maxAllowedWidth / maxLineWidth;
                    }

                    float capH = font.GetAscent("DCS0123456789", fontSize);
                    if (capH <= 0f)
                    {
                        capH = fontSize * 0.72f;
                    }

                    float gap = fontSize * 0.22f;
                    float totalBlockH = (lines.Length * capH) + ((lines.Length - 1) * gap);
                    float maxAllowedHeight = logoH * 0.78f;
                    if (totalBlockH > maxAllowedHeight && totalBlockH > 0f)
                    {
                        float vScale = maxAllowedHeight / totalBlockH;
                        fontSize *= vScale;
                        capH *= vScale;
                        gap *= vScale;
                        totalBlockH = (lines.Length * capH) + ((lines.Length - 1) * gap);
                    }

                    formCanvas.SaveState();
                    formCanvas.SetFillColor(iText.Kernel.Colors.ColorConstants.BLACK);

                    if (lines.Length == 1)
                    {
                        float lineX = centerX - (font.GetWidth(lines[0], fontSize) / 2f);
                        float baselineY = centerY - (capH / 2f);

                        formCanvas.BeginText();
                        formCanvas.SetFontAndSize(font, fontSize);
                        formCanvas.MoveText(lineX, baselineY);
                        formCanvas.ShowText(lines[0]);
                        formCanvas.EndText();
                    }
                    else
                    {
                        float topBaseline = centerY + (totalBlockH / 2f) - capH;
                        for (int i = 0; i < lines.Length; i++)
                        {
                            float lineX = centerX - (font.GetWidth(lines[i], fontSize) / 2f);
                            float baselineY = topBaseline - (i * (capH + gap));

                            formCanvas.BeginText();
                            formCanvas.SetFontAndSize(font, fontSize);
                            formCanvas.MoveText(lineX, baselineY);
                            formCanvas.ShowText(lines[i]);
                            formCanvas.EndText();
                        }
                    }

                    formCanvas.RestoreState();
                }
            }

            var (a, b, c, d, e, f) = GetFormMatrix(
                placement.VisX, placement.VisY, placement.SizePt,
                rawW, rawH, originX, originY,
                rotation);

            var canvas = new PdfCanvas(page);
            canvas.AddXObjectWithTransformationMatrix(form, a, b, c, d, e, f);

            _logger.LogDebug(
                "Страница {PageNumber}/{TotalPages}: QR-код #{FormattedId} успешно нанесён [размер {SizeMm:F1} мм, X={VisX:F1}, Y={VisY:F1} пт, поворот {Rotation}°]",
                pageNum, totalPages, formattedId, placement.SizeMm, placement.VisX, placement.VisY, rotation);
        }
    }

    private PlacementResult CalculatePlacement(PdfPage page, iText.Kernel.Geom.Rectangle pageBox, int rotation, int pageNum)
    {
        float rawW = pageBox.GetWidth();
        float rawH = pageBox.GetHeight();
        float originX = pageBox.GetLeft();
        float originY = pageBox.GetBottom();

        // Определение визуальных размеров страницы (как видит пользователь в просмотрщике)
        bool isSwapped = rotation == 90 || rotation == 270;
        float visW = isSwapped ? rawH : rawW;
        float visH = isSwapped ? rawW : rawH;

        float offsetXPts = Options.OffsetXMm * PointsPerMm;
        float offsetYPts = Options.OffsetYMm * PointsPerMm;

        // 1. Ручной режим (Manual)
        if (Options.PositioningMode == StampPositioningMode.Manual)
        {
            float manualSizePt = Options.MaxQrSizeMm * PointsPerMm;
            return new PlacementResult(
                Options.ManualA4X + offsetXPts,
                Options.ManualA4Y + offsetYPts,
                Options.MaxQrSizeMm,
                manualSizePt);
        }

        bool isA4 = Math.Abs(visW - 595.3f) < 20 && Math.Abs(visH - 841.9f) < 20;

        // По ГОСТ 2.104:
        // Лист 1 (А4) — титульный лист (без штампа)
        // Лист 2 (А4) — первый текстовый лист, штамп Форма 2 (40 мм)
        // Лист 3+ (А4) — последующие текстовые листы (ВОР, спецификации и т.д.), штамп Форма 2а (15 мм)
        // Большие чертежные листы (А3, А2, А1, А0) — основной штамп Форма 1 (55 мм)
        float defaultHeightMm = isA4
            ? (pageNum <= 2 ? 40f : 15f)
            : 55f;

        // Кандидаты размеров для адаптивного сжатия: Max -> Mid -> Min
        float[] candidateSizesMm = GetCandidateSizes(Options.MaxQrSizeMm, Options.MinQrSizeMm);

        // 2. Интеллектуальный поиск (SmartDetect) с адаптивным сжатием
        if (Options.PositioningMode == StampPositioningMode.SmartDetect)
        {
            using var detector = DetectStampBoundary(page, rawW, rawH, rotation, visW, visH, originX, originY);
            if (detector != null)
            {
                detector.InitializeScanImage();

                bool isFreeTextDocument = isA4 && !detector.StampTopY.HasValue && !detector.AnchorY.HasValue && !detector.RightFrameX.HasValue && detector.OccupiedBoxes.Count > 50;

                // Для текстовых документов без чертёжного штампа (приказы, подтверждения соответствия, записки)
                if (isFreeTextDocument)
                {
                    var textWin = FindFreeTextPlacement(detector, visW, visH, candidateSizesMm, offsetXPts, offsetYPts);
                    return new PlacementResult(textWin.X, textWin.Y, textWin.SizeMm, textWin.SizePt);
                }

                float bottomMargin = detector.BottomFrameY ?? (5f * PointsPerMm);
                float rightEdge = detector.RightFrameX.HasValue && detector.RightFrameX.Value <= visW - 4
                    ? detector.RightFrameX.Value
                    : (detector.AnchorX.HasValue ? detector.AnchorX.Value + (48f * PointsPerMm) : visW - (8f * PointsPerMm));

                float stampWidth = 185f * PointsPerMm;
                float stampLeft = Math.Max(0, rightEdge - stampWidth);

                bool isTitlePage = isA4 && pageNum == 1 && detector.IsTitlePage;

                // Для титульного листа штамп отсутствует — ищем свободное место в нижнем правом углу внутри рамки
                if (isTitlePage)
                {
                    var titleWin = FindTitlePlacement(detector, visW, visH, rightEdge, bottomMargin, candidateSizesMm, offsetXPts, offsetYPts);
                    if (titleWin != null)
                    {
                        return new PlacementResult(titleWin.X, titleWin.Y, titleWin.SizeMm, titleWin.SizePt);
                    }
                }

                // Определение верхней границы штампа любой высоты (15 мм, 40 мм, 55 мм или кастомный)
                float stampTop = detector.StampTopY.HasValue
                    ? detector.StampTopY.Value
                    : (detector.AnchorY.HasValue
                        ? detector.AnchorY.Value + (28f * PointsPerMm)
                        : bottomMargin + (defaultHeightMm * PointsPerMm));

                // Запретная зона штампа (ни в коем случае не задевать штамп)
                var stampRect = new RectangleF(stampLeft - 2f, 0, (rightEdge - stampLeft) + 5f, stampTop + (0.5f * PointsPerMm));

                float xIdeal = rightEdge - (1.5f * PointsPerMm) + offsetXPts;
                float yIdeal = Math.Clamp(stampTop + (0.8f * PointsPerMm) + offsetYPts, 0, visH);

                CandidatePosition? chosen = null;
                float winningSizeMm = candidateSizesMm[0];
                float winningSizePt = winningSizeMm * PointsPerMm;

                // Разделение поиска на две зоны:
                // Зона 1 (Приоритетная): непосредственно над штампом (высота до 25 мм)
                // Зона 2 (Вторичная): выше штампа (до 60 мм), если в Зоне 1 места нет
                float zone1MaxY = stampTop + (25f * PointsPerMm);
                float zone2MaxY = Math.Min(visH * 0.45f, stampTop + (60f * PointsPerMm));

                // Фаза 1: Поиск в Зоне 1 с адаптивным уменьшением Max -> Mid -> Min
                // Если меньший размер (17 или 14 мм) помещается над штампом — уменьшаемся и остаемся над штампом,
                // вместо того чтобы прыгать на 100-150 мм вверх в таблицы чертежа!
                foreach (float szMm in candidateSizesMm)
                {
                    float szPt = szMm * PointsPerMm;
                    float xMin = Math.Max(visW * 0.50f, stampLeft);
                    var candidates = GenerateCandidates(szPt, szMm, xIdeal - szPt, xMin, yIdeal, zone1MaxY, stampRect, detector, yIdeal, xIdeal);
                    var clean = candidates.Where(c => c.Collisions == 0).OrderBy(c => c.DistPenalty).FirstOrDefault();
                    if (clean != null)
                    {
                        chosen = clean;
                        winningSizeMm = szMm;
                        winningSizePt = szPt;
                        break;
                    }
                }

                // Фаза 2: Если в Зоне 1 совсем нет места даже для минимального размера — ищем в Зоне 2
                if (chosen == null && zone2MaxY > zone1MaxY)
                {
                    foreach (float szMm in candidateSizesMm)
                    {
                        float szPt = szMm * PointsPerMm;
                        float xMin = Math.Max(visW * 0.50f, stampLeft);
                        var candidates = GenerateCandidates(szPt, szMm, xIdeal - szPt, xMin, zone1MaxY, zone2MaxY, stampRect, detector, yIdeal, xIdeal);
                        var clean = candidates.Where(c => c.Collisions == 0).OrderBy(c => c.DistPenalty).FirstOrDefault();
                        if (clean != null)
                        {
                            chosen = clean;
                            winningSizeMm = szMm;
                            winningSizePt = szPt;
                            break;
                        }
                    }
                }

                // Фаза 3: Fallback — если чистого места нет вообще, берем минимальный размер в Зоне 1 (прямо над штампом)
                // с наименьшим перекрытием элементов чертежа (строго 0 перекрытия со штампом!)
                if (chosen == null)
                {
                    winningSizeMm = candidateSizesMm.Last();
                    winningSizePt = winningSizeMm * PointsPerMm;
                    float xMin = Math.Max(visW * 0.50f, stampLeft);
                    var candidates = GenerateCandidates(winningSizePt, winningSizeMm, xIdeal - winningSizePt, xMin, yIdeal, zone1MaxY, stampRect, detector, yIdeal, xIdeal);
                    chosen = candidates.OrderBy(c => c.OverlapArea).ThenBy(c => c.DistPenalty).FirstOrDefault();
                }

                float finalVisX = chosen != null
                    ? Math.Clamp(chosen.X, 0, visW - winningSizePt)
                    : Math.Clamp(xIdeal - winningSizePt, 0, visW - winningSizePt);

                float finalVisY = chosen != null
                    ? Math.Clamp(chosen.Y, 0, visH - winningSizePt)
                    : Math.Clamp(yIdeal, 0, visH - winningSizePt);

                return new PlacementResult(finalVisX, finalVisY, winningSizeMm, winningSizePt);
            }
        }

        // 3. Режим по ГОСТ (GostDefault или базовый fallback)
        float defMargin = 5f * PointsPerMm;
        float defStampTop = defMargin + (defaultHeightMm * PointsPerMm);
        float defSizePt = Options.MaxQrSizeMm * PointsPerMm;

        float defX = visW - (6.5f * PointsPerMm) - defSizePt + offsetXPts;
        float defY = defStampTop + (2.5f * PointsPerMm) + offsetYPts;

        defX = Math.Clamp(defX, 0, visW - defSizePt);
        defY = Math.Clamp(defY, 0, visH - defSizePt);

        return new PlacementResult(defX, defY, Options.MaxQrSizeMm, defSizePt);
    }

    private static List<CandidatePosition> GenerateCandidates(
        float szPt,
        float szMm,
        float xStart,
        float xEnd,
        float yStart,
        float yEnd,
        RectangleF stampRect,
        SmartStampDetector detector,
        float yIdeal,
        float xIdeal)
    {
        var list = new List<CandidatePosition>();
        float stepX = 1.0f * PointsPerMm;
        float stepY = 0.8f * PointsPerMm;

        for (float y = yStart; y <= yEnd; y += stepY)
        {
            for (float x = xStart; x >= xEnd; x -= stepX)
            {
                var candRect = new RectangleF(x, y, szPt, szPt);
                if (candRect.IntersectsWith(stampRect))
                    continue;

                int coll = 0;
                float area = 0f;

                if (detector.HasRasterCollision(x, y, szPt))
                {
                    coll++;
                    area += (szPt * szPt);
                }

                foreach (var occ in detector.OccupiedBoxes)
                {
                    if (candRect.IntersectsWith(occ))
                    {
                        coll++;
                        var inter = RectangleF.Intersect(candRect, occ);
                        area += (inter.Width * inter.Height);
                    }
                }

                float dist = ((xIdeal - (x + szPt)) * 0.8f) + ((y - yIdeal) * 1.5f);
                list.Add(new CandidatePosition(x, y, szPt, szMm, coll, area, dist));
            }
        }

        return list;
    }

    private CandidatePosition? FindTitlePlacement(
        SmartStampDetector detector,
        float visW,
        float visH,
        float rightEdge,
        float bottomMargin,
        float[] candidateSizesMm,
        float offsetXPts,
        float offsetYPts)
    {
        CandidatePosition? best = null;

        foreach (float sizeMm in candidateSizesMm)
        {
            float szPt = sizeMm * PointsPerMm;
            float xIdeal = rightEdge - szPt - (3f * PointsPerMm) + offsetXPts;
            float yIdeal = bottomMargin + (3f * PointsPerMm) + offsetYPts;

            float xMin = Math.Max(visW * 0.50f, rightEdge - (100f * PointsPerMm));
            float xMax = xIdeal;
            float yMin = yIdeal;
            float yMax = Math.Min(visH * 0.25f, bottomMargin + (50f * PointsPerMm));

            var candidates = new List<CandidatePosition>();

            for (float y = yMin; y <= yMax; y += 2f * PointsPerMm)
            {
                for (float x = xMax; x >= xMin; x -= 3f * PointsPerMm)
                {
                    int collisions = 0;
                    float overlapArea = 0f;

                    if (detector.HasRasterCollision(x, y, szPt))
                    {
                        collisions++;
                        overlapArea += (szPt * szPt);
                    }

                    var candRect = new RectangleF(x, y, szPt, szPt);
                    foreach (var occ in detector.OccupiedBoxes)
                    {
                        if (candRect.IntersectsWith(occ))
                        {
                            collisions++;
                            var inter = RectangleF.Intersect(candRect, occ);
                            overlapArea += (inter.Width * inter.Height);
                        }
                    }

                    float distPenalty = ((xIdeal - x) * 0.8f) + ((y - yIdeal) * 1.0f);
                    candidates.Add(new CandidatePosition(x, y, szPt, sizeMm, collisions, overlapArea, distPenalty));
                }
            }

            var clean = candidates.Where(c => c.Collisions == 0).OrderBy(c => c.DistPenalty).FirstOrDefault();
            if (clean != null)
            {
                if (clean.DistPenalty < 20f)
                    return clean;

                if (best == null || clean.DistPenalty < best.DistPenalty)
                    best = clean;
            }

            if (best == null && sizeMm == candidateSizesMm.Last())
                best = candidates.OrderBy(c => c.OverlapArea).ThenBy(c => c.DistPenalty).FirstOrDefault();
        }

        return best;
    }

    private CandidatePosition FindFreeTextPlacement(
        SmartStampDetector detector,
        float visW,
        float visH,
        float[] candidateSizesMm,
        float offsetXPts,
        float offsetYPts)
    {
        float rightEdge = visW - (6f * PointsPerMm);
        float bottomMargin = 4f * PointsPerMm;
        CandidatePosition? bestFallback = null;

        // Фаза 1: Приоритетный поиск в правом нижнем углу листа с адаптивным уменьшением размера
        foreach (float szMm in candidateSizesMm)
        {
            float szPt = szMm * PointsPerMm;
            float xIdeal = rightEdge - szPt + offsetXPts;
            float yIdeal = bottomMargin + offsetYPts;

            var candidates = new List<CandidatePosition>();
            for (float y = yIdeal; y <= Math.Min(visH * 0.35f, 200f); y += 2.5f)
            {
                for (float x = xIdeal; x >= Math.Max(visW * 0.50f, rightEdge - (100f * PointsPerMm)); x -= 3f)
                {
                    var candRect = new RectangleF(x, y, szPt, szPt);
                    int coll = 0;
                    float area = 0f;
                    if (detector.HasRasterCollision(x, y, szPt))
                    {
                        coll++;
                        area += (szPt * szPt);
                    }

                    foreach (var occ in detector.OccupiedBoxes)
                    {
                        if (candRect.IntersectsWith(occ))
                        {
                            coll++;
                            var inter = RectangleF.Intersect(candRect, occ);
                            area += (inter.Width * inter.Height);
                        }
                    }

                    float dist = ((xIdeal - x) * 0.8f) + ((y - yIdeal) * 1.0f);
                    candidates.Add(new CandidatePosition(x, y, szPt, szMm, coll, area, dist));
                }
            }

            var clean = candidates.Where(c => c.Collisions == 0).OrderBy(c => c.DistPenalty).FirstOrDefault();
            if (clean != null)
                return clean;

            var currentBest = candidates.OrderBy(c => c.OverlapArea).ThenBy(c => c.DistPenalty).FirstOrDefault();
            if (bestFallback == null || (currentBest != null && currentBest.OverlapArea < bestFallback.OverlapArea))
                bestFallback = currentBest;
        }

        // Фаза 2: Если даже минимальный размер не влез в правый угол — ищем по всему нижнему полю страницы
        foreach (float szMm in candidateSizesMm)
        {
            float szPt = szMm * PointsPerMm;
            float xIdeal = rightEdge - szPt + offsetXPts;
            float yIdeal = bottomMargin + offsetYPts;

            var candidatesBottom = new List<CandidatePosition>();
            for (float y = yIdeal; y <= bottomMargin + (15f * PointsPerMm); y += 2.5f)
            {
                for (float x = visW * 0.50f; x >= 15f * PointsPerMm; x -= 3f)
                {
                    var candRect = new RectangleF(x, y, szPt, szPt);
                    int coll = 0;
                    float area = 0f;
                    if (detector.HasRasterCollision(x, y, szPt))
                    {
                        coll++;
                        area += (szPt * szPt);
                    }

                    foreach (var occ in detector.OccupiedBoxes)
                    {
                        if (candRect.IntersectsWith(occ))
                        {
                            coll++;
                            var inter = RectangleF.Intersect(candRect, occ);
                            area += (inter.Width * inter.Height);
                        }
                    }

                    float dist = ((xIdeal - x) * 0.8f) + ((y - yIdeal) * 1.0f);
                    candidatesBottom.Add(new CandidatePosition(x, y, szPt, szMm, coll, area, dist));
                }
            }

            var cleanBottom = candidatesBottom.Where(c => c.Collisions == 0).OrderBy(c => c.DistPenalty).FirstOrDefault();
            if (cleanBottom != null)
                return cleanBottom;

            var currentBest = candidatesBottom.OrderBy(c => c.OverlapArea).ThenBy(c => c.DistPenalty).FirstOrDefault();
            if (bestFallback == null || (currentBest != null && currentBest.OverlapArea < bestFallback.OverlapArea))
                bestFallback = currentBest;
        }

        return bestFallback ?? new CandidatePosition(rightEdge - (candidateSizesMm.Last() * PointsPerMm), bottomMargin, candidateSizesMm.Last() * PointsPerMm, candidateSizesMm.Last(), 0, 0f, 0f);
    }

    private static float[] GetCandidateSizes(float maxMm, float minMm)
    {
        float max = Math.Max(8f, maxMm);
        float min = Math.Clamp(minMm, 8f, max);
        var sizes = new List<float>();
        for (float s = max; s >= min - 0.01f; s -= 1.5f)
        {
            sizes.Add((float)Math.Round(s, 1));
        }
        if (!sizes.Contains(min))
            sizes.Add(min);
        return sizes.Distinct().OrderByDescending(s => s).ToArray();
    }

    /// <summary>
    /// Рассчитывает матрицу аффинного преобразования [a, b, c, d, e, f] для прямого нанесения FormXObject на страницу PDF
    /// с помощью PdfCanvas.AddXObjectWithTransformationMatrix.
    /// Гарантирует правильную ориентацию штампа при любых углах поворота страницы (0, 90, 180, 270) и смещениях CropBox/MediaBox.
    /// </summary>
    private static (float A, float B, float C, float D, float E, float F) GetFormMatrix(
        float visX, float visY, float sizePt,
        float rawW, float rawH, float x0, float y0, int rotation)
    {
        return rotation switch
        {
            90 => (
                0f,
                1f,
                -1f,
                0f,
                x0 + rawW - visY,
                y0 + visX
            ),
            180 => (
                -1f,
                0f,
                0f,
                -1f,
                x0 + rawW - visX,
                y0 + rawH - visY
            ),
            270 => (
                0f,
                -1f,
                1f,
                0f,
                x0 + visY,
                y0 + rawH - visX
            ),
            _ => (
                1f,
                0f,
                0f,
                1f,
                x0 + visX,
                y0 + visY
            )
        };
    }

    private static PdfFont GetBadgeFont()
    {
        string[] candidatePaths = OperatingSystem.IsWindows()
            ? new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arialbd.ttf"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")
            }
            : new[]
            {
                "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
                "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
                "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf",
                "/usr/share/fonts/dejavu/DejaVuSans-Bold.ttf"
            };

        foreach (var path in candidatePaths)
        {
            if (File.Exists(path))
            {
                try
                {
                    return PdfFontFactory.CreateFont(path, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.PREFER_EMBEDDED);
                }
                catch { }
            }
        }

        return PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);
    }

    public static QRCodeGenerator.ECCLevel ResolveEccLevel(StampOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.BadgeType != QrBadgeType.None)
        {
            return QRCodeGenerator.ECCLevel.H;
        }

        return (options.EccLevel ?? "H").Trim().ToUpperInvariant() switch
        {
            "L" => QRCodeGenerator.ECCLevel.L,
            "M" => QRCodeGenerator.ECCLevel.M,
            "Q" => QRCodeGenerator.ECCLevel.Q,
            _   => QRCodeGenerator.ECCLevel.H
        };
    }

    private byte[] GenerateQrImage(string payload, float _)
    {
        var ecc = ResolveEccLevel(Options);
        using var qrCodeData = QRCodeGenerator.GenerateQrCode(payload, ecc);
        var qrCode = new PngByteQRCode(qrCodeData);
        return qrCode.GetGraphic(20, drawQuietZones: false);
    }

    private sealed record CandidatePosition(float X, float Y, float SizePt, float SizeMm, int Collisions, float OverlapArea, float DistPenalty);

    private sealed record PlacementResult(float VisX, float VisY, float SizeMm, float SizePt);

    private SmartStampDetector? DetectStampBoundary(
        PdfPage page, float rawW, float rawH, int rotation, float visW, float visH, float originX, float originY)
    {
        try
        {
            var detector = new SmartStampDetector(rawW, rawH, rotation, visW, visH, originX, originY);
            var processor = new PdfCanvasProcessor(detector);
            processor.ProcessPageContent(page);
            return detector;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SmartDetect: не удалось распознать занятое пространство и границы штампа.");
            return null;
        }
    }

    public sealed class SmartStampDetector : IEventListener, IDisposable
    {
        private readonly float _rawW;
        private readonly float _rawH;
        private readonly int _rotation;
        private readonly float _visW;
        private readonly float _visH;
        private readonly float _originX;
        private readonly float _originY;

        public List<RectangleF> OccupiedBoxes { get; } = new();
        public float? RightFrameX { get; private set; }
        public float? BottomFrameY { get; private set; }
        public float? AnchorX { get; private set; }
        public float? AnchorY { get; private set; }
        public byte[]? PageImageBytes { get; private set; }
        private readonly List<float> _wideLineYs = new();

        /// <summary>
        /// Верхняя грань штампа в визуальном пространстве по ГОСТ 2.104 (Форма 2а = 15 мм, Форма 1 = 55 мм, Форма 2 = 40 мм).
        /// </summary>
        public float? StampTopY
        {
            get
            {
                float bMargin = BottomFrameY ?? (5f * PointsPerMm);
                var line15 = _wideLineYs.Where(y => (y - bMargin) >= 13f * PointsPerMm && (y - bMargin) <= 18f * PointsPerMm).ToList();
                if (line15.Count > 0) return line15.Max();

                var line55 = _wideLineYs.Where(y => (y - bMargin) >= 52f * PointsPerMm && (y - bMargin) <= 60f * PointsPerMm).ToList();
                if (line55.Count > 0) return line55.Max();

                var line40 = _wideLineYs.Where(y => (y - bMargin) >= 37f * PointsPerMm && (y - bMargin) <= 45f * PointsPerMm).ToList();
                if (line40.Count > 0) return line40.Max();

                if (_wideLineYs.Count > 0)
                    return _wideLineYs.OrderBy(y => y).FirstOrDefault();

                return null;
            }
        }

        public bool IsTitlePage => !StampTopY.HasValue && !AnchorY.HasValue && OccupiedBoxes.Count < 60;

        public SmartStampDetector(
            float rawW, float rawH, int rotation, float visW, float visH, float originX, float originY)
        {
            _rawW = rawW;
            _rawH = rawH;
            _rotation = rotation;
            _visW = visW;
            _visH = visH;
            _originX = originX;
            _originY = originY;
        }

        public void InitializeScanImage()
        {
        }

        public bool HasRasterCollision(float visX, float visY, float szPt, float threshold = 0.001f)
        {
            return false;
        }

        public void Dispose()
        {
        }

        private (float VisX, float VisY) ToVisual(float rawX, float rawY)
        {
            float normX = rawX - _originX;
            float normY = rawY - _originY;

            return _rotation switch
            {
                90  => (normY, _rawW - normX),
                180 => (_rawW - normX, _rawH - normY),
                270 => (_rawH - normY, normX),
                _   => (normX, normY)
            };
        }

        public void EventOccurred(IEventData data, EventType type)
        {
            if (type == EventType.RENDER_PATH && data is PathRenderInfo pri)
            {
                var ctm = pri.GetCtm();
                var path = pri.GetPath();
                foreach (var sub in path.GetSubpaths())
                {
                    var startPt = sub.GetStartPoint();
                    if (startPt == null) continue;
                    var currentPt = startPt;

                    foreach (var seg in sub.GetSegments())
                    {
                        var pts = seg.GetBasePoints();
                        if (pts == null || pts.Count == 0) continue;
                        var endPt = pts.Last();

                        float origX1 = (float)currentPt.GetX(), origY1 = (float)currentPt.GetY();
                        float origX2 = (float)endPt.GetX(), origY2 = (float)endPt.GetY();
                        currentPt = endPt;

                        float rx1, ry1, rx2, ry2;
                        if (ctm != null)
                        {
                            var v1 = new iText.Kernel.Geom.Vector(origX1, origY1, 1).Cross(ctm);
                            var v2 = new iText.Kernel.Geom.Vector(origX2, origY2, 1).Cross(ctm);
                            rx1 = v1.Get(0); ry1 = v1.Get(1);
                            rx2 = v2.Get(0); ry2 = v2.Get(1);
                        }
                        else
                        {
                            rx1 = origX1; ry1 = origY1;
                            rx2 = origX2; ry2 = origY2;
                        }

                        var (vx1, vy1) = ToVisual(rx1, ry1);
                        var (vx2, vy2) = ToVisual(rx2, ry2);

                        // Вертикальная линия правой рамки чертежа (в визуальном пространстве)
                        if (Math.Abs(vx1 - vx2) < 2.5f && Math.Abs(_visW - vx1) >= 8 && Math.Abs(_visW - vx1) <= 35 && Math.Abs(vy1 - vy2) > 150)
                        {
                            if (!RightFrameX.HasValue || vx1 > RightFrameX.Value)
                                RightFrameX = vx1;
                        }

                        // Горизонтальная линия нижней рамки чертежа (в визуальном пространстве)
                        if (Math.Abs(vy1 - vy2) < 2.5f && vy1 >= 8 && vy1 <= 35 && Math.Abs(vx1 - vx2) > 150)
                        {
                            if (!BottomFrameY.HasValue || vy1 < BottomFrameY.Value)
                                BottomFrameY = vy1;
                        }

                        // Сбор потенциальных горизонтальных граней штампа (~185 мм)
                        if (Math.Abs(vy1 - vy2) < 2.5f && vy1 >= 25 && vy1 <= 220)
                        {
                            float maxVX = Math.Max(vx1, vx2);
                            float minVX = Math.Min(vx1, vx2);
                            float len = maxVX - minVX;

                            if (maxVX > _visW - 40 && len >= (170f * PointsPerMm))
                            {
                                if (!_wideLineYs.Any(y => Math.Abs(y - vy1) < 1.5f))
                                    _wideLineYs.Add(vy1);
                            }
                        }

                        // Регистрация линий чертежа/таблиц в рабочей зоне (даже если линия пересекает всю страницу)
                        float lineMinX = Math.Min(vx1, vx2);
                        float lineMaxX = Math.Max(vx1, vx2);
                        float lineMinY = Math.Min(vy1, vy2);
                        float lineMaxY = Math.Max(vy1, vy2);

                        if (lineMinX < _visW - 5 && lineMinY < _visH * 0.55f && lineMaxY > 10)
                        {
                            float boxX1 = Math.Max(lineMinX, 5f);
                            float boxX2 = Math.Min(lineMaxX, _visW - 5);
                            float w = Math.Max(1.5f, boxX2 - boxX1);
                            float h = Math.Max(1.5f, lineMaxY - lineMinY);

                            if (w > 3f || h > 3f)
                            {
                                OccupiedBoxes.Add(new RectangleF(boxX1 - 1f, lineMinY - 1f, w + 2f, h + 2f));
                            }
                        }
                    }
                }
            }
            else if (type == EventType.RENDER_TEXT && data is TextRenderInfo tri)
            {
                string text = tri.GetText().Trim();
                if (string.IsNullOrEmpty(text))
                    return;

                var descent = tri.GetDescentLine();
                var ascent = tri.GetAscentLine();
                if (descent != null && ascent != null)
                {
                    var (p1x, p1y) = ToVisual((float)descent.GetStartPoint().Get(0), (float)descent.GetStartPoint().Get(1));
                    var (p2x, p2y) = ToVisual((float)ascent.GetEndPoint().Get(0), (float)ascent.GetEndPoint().Get(1));

                    float xMin = Math.Min(p1x, p2x);
                    float xMax = Math.Max(p1x, p2x);
                    float yMin = Math.Min(p1y, p2y);
                    float yMax = Math.Max(p1y, p2y);

                    float w = xMax - xMin;
                    float h = yMax - yMin;

                    if (w > 0.5f && h > 0.5f && xMin > 5f && yMin < _visH * 0.55f)
                    {
                        OccupiedBoxes.Add(new RectangleF(xMin, yMin, w, h));
                    }
                }

                if (AnchorX == null)
                {
                    if (text.Contains("Стадия", StringComparison.OrdinalIgnoreCase) ||
                        text.Contains("Масштаб", StringComparison.OrdinalIgnoreCase) ||
                        text.Contains("Листов", StringComparison.OrdinalIgnoreCase))
                    {
                        var baseline = tri.GetBaseline();
                        if (baseline != null)
                        {
                            var sp = baseline.GetStartPoint();
                            var (vAnchorX, vAnchorY) = ToVisual((float)sp.Get(0), (float)sp.Get(1));
                            AnchorX = vAnchorX;
                            AnchorY = vAnchorY;
                        }
                    }
                }
            }
            else if (type == EventType.RENDER_IMAGE && data is ImageRenderInfo iri)
            {
                if (PageImageBytes == null)
                {
                    var img = iri.GetImage();
                    PageImageBytes = img?.GetImageBytes();
                }

                var ctm = iri.GetImageCtm();
                float rx = (float)ctm.Get(6);
                float ry = (float)ctm.Get(7);
                float rw = (float)ctm.Get(0);
                float rh = (float)ctm.Get(4);

                var (vx1, vy1) = ToVisual(rx, ry);
                var (vx2, vy2) = ToVisual(rx + rw, ry + rh);

                float imgMinX = Math.Min(vx1, vx2);
                float imgMinY = Math.Min(vy1, vy2);
                float imgW = Math.Abs(vx2 - vx1);
                float imgH = Math.Abs(vy2 - vy1);

                if (imgMinX > _visW * 0.45f && imgMinY < _visH * 0.55f)
                {
                    // Исключаем ранее нанесённые QR-коды
                    if (Math.Abs(imgW - (20f * PointsPerMm)) > 5 || Math.Abs(imgH - (20f * PointsPerMm)) > 5)
                    {
                        OccupiedBoxes.Add(new RectangleF(imgMinX, imgMinY, imgW, imgH));
                    }
                }
            }
        }

        public ICollection<EventType> GetSupportedEvents() =>
            new[] { EventType.RENDER_PATH, EventType.RENDER_TEXT, EventType.RENDER_IMAGE };
    }
}
