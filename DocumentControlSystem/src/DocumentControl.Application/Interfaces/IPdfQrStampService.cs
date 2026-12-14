namespace DocumentControl.Application.Interfaces;
using DocumentControl.Application.Common;

/// <summary>
/// Параметры запроса на нанесение штампа и QR-кода на PDF-документ.
/// </summary>
public sealed record QrStampRequest(
    string SourceFilePath,
    string DestinationFilePath,
    string FormattedId,
    string PackageName,
    int SequenceNumber
);

/// <summary>
/// Сервис нанесения штампа и QR-кода на чертежи в формате PDF.
/// </summary>
public interface IPdfQrStampService
{
    /// <summary>
    /// Наносит QR-код на исходный PDF файл и сохраняет результат в целевой файл.
    /// </summary>
    Result StampPdf(QrStampRequest request);
}
