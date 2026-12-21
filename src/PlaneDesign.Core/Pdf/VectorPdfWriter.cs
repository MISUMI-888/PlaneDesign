using System.Globalization;
using System.Text;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Pdf;

public static class VectorPdfWriter
{
    public const double MmToPt = 72.0 / 25.4;
    public const double DefaultStrokeWidthMm = 0.35;

    public static readonly PageSizeMm A4Landscape = new(297.0, 210.0);
    public static readonly PageSizeMm A4Portrait = new(210.0, 297.0);
    public static readonly PageSizeMm A3Landscape = new(420.0, 297.0);
    public static readonly PageSizeMm A3Portrait = new(297.0, 420.0);

    internal const double PtToMm = 25.4 / 72.0;

    internal static string FormatPt(double valuePt) =>
        valuePt.ToString("F4", CultureInfo.InvariantCulture);

    internal static string FormatMmAsPt(double valueMm) =>
        FormatPt(valueMm * MmToPt);

    public static void WriteFileAtomically(string outputPath, byte[] bytes) =>
        AtomicFileWriter.WriteBytesAtomically(outputPath, bytes);
}

public readonly record struct PageSizeMm(double WidthMm, double HeightMm);

/// <summary>
/// 1 ページ分のベクター描画コマンドを構築するビルダー。
/// 座標系は左下原点 (0, 0) mm、+X 右方向、+Y 上方向。
/// </summary>
public sealed class PdfPageBuilder
{
    private readonly StringBuilder _stream = new(2048);

    internal PdfPageBuilder(PageSizeMm pageSize)
    {
        NumericGuards.EnsurePositive(pageSize.WidthMm, nameof(pageSize));
        NumericGuards.EnsurePositive(pageSize.HeightMm, nameof(pageSize));
        PageSize = pageSize;
    }

    public PageSizeMm PageSize { get; }

    public bool HasNonAsciiSubstitutions { get; private set; }

    public void SetRoundLineCapAndJoin()
    {
        _stream.Append("1 J\n1 j\n");
    }

    public void SetDashPattern(double dashMm, double gapMm)
    {
        NumericGuards.EnsurePositive(dashMm, nameof(dashMm));
        NumericGuards.EnsurePositive(gapMm, nameof(gapMm));
        _stream.Append('[')
               .Append(VectorPdfWriter.FormatMmAsPt(dashMm))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(gapMm))
               .Append("] 0 d\n");
    }

    public void ClearDashPattern()
    {
        _stream.Append("[] 0 d\n");
    }

    public void SetStrokeGray(double gray01)
    {
        var clamped = Math.Clamp(gray01, 0.0, 1.0);
        _stream.Append(clamped.ToString("F3", CultureInfo.InvariantCulture)).Append(" G\n");
    }

    public void DrawLine(
        Point2D startMm,
        Point2D endMm,
        double strokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm)
    {
        NumericGuards.EnsureFinite(startMm, nameof(startMm));
        NumericGuards.EnsureFinite(endMm, nameof(endMm));
        NumericGuards.EnsurePositive(strokeWidthMm, nameof(strokeWidthMm));

        AppendStrokeWidth(strokeWidthMm);
        _stream.Append(VectorPdfWriter.FormatMmAsPt(startMm.X))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(startMm.Y))
               .Append(" m\n");
        _stream.Append(VectorPdfWriter.FormatMmAsPt(endMm.X))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(endMm.Y))
               .Append(" l\nS\n");
    }

    public void DrawPolyline(
        IReadOnlyList<Point2D> pointsMm,
        bool closed = false,
        double strokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm)
    {
        ArgumentNullException.ThrowIfNull(pointsMm);
        NumericGuards.EnsurePositive(strokeWidthMm, nameof(strokeWidthMm));

        if (pointsMm.Count < 2)
        {
            throw new ArgumentException("Polyline must contain at least 2 points.", nameof(pointsMm));
        }

        for (var i = 0; i < pointsMm.Count; i++)
        {
            NumericGuards.EnsureFinite(pointsMm[i], nameof(pointsMm));
        }

        AppendStrokeWidth(strokeWidthMm);
        var first = pointsMm[0];
        _stream.Append(VectorPdfWriter.FormatMmAsPt(first.X))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(first.Y))
               .Append(" m\n");

        for (var i = 1; i < pointsMm.Count; i++)
        {
            var pt = pointsMm[i];
            _stream.Append(VectorPdfWriter.FormatMmAsPt(pt.X))
                   .Append(' ')
                   .Append(VectorPdfWriter.FormatMmAsPt(pt.Y))
                   .Append(" l\n");
        }

        if (closed)
        {
            _stream.Append("h\n");
        }

        _stream.Append("S\n");
    }

    public void DrawRect(
        double xMm,
        double yMm,
        double widthMm,
        double heightMm,
        double strokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm)
    {
        NumericGuards.EnsureFinite(xMm, nameof(xMm));
        NumericGuards.EnsureFinite(yMm, nameof(yMm));
        NumericGuards.EnsurePositive(widthMm, nameof(widthMm));
        NumericGuards.EnsurePositive(heightMm, nameof(heightMm));
        NumericGuards.EnsurePositive(strokeWidthMm, nameof(strokeWidthMm));

        AppendStrokeWidth(strokeWidthMm);
        _stream.Append(VectorPdfWriter.FormatMmAsPt(xMm))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(yMm))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(widthMm))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(heightMm))
               .Append(" re\nS\n");
    }

    public void DrawText(string text, double xMm, double yMm, double fontSizePt = 8.0)
    {
        ArgumentNullException.ThrowIfNull(text);
        NumericGuards.EnsureFinite(xMm, nameof(xMm));
        NumericGuards.EnsureFinite(yMm, nameof(yMm));
        NumericGuards.EnsurePositive(fontSizePt, nameof(fontSizePt));

        var escaped = SanitizeAndEscapePdfLiteral(text);
        _stream.Append("BT /F1 ")
               .Append(VectorPdfWriter.FormatPt(fontSizePt))
               .Append(" Tf ")
               .Append(VectorPdfWriter.FormatMmAsPt(xMm))
               .Append(' ')
               .Append(VectorPdfWriter.FormatMmAsPt(yMm))
               .Append(" Td (")
               .Append(escaped)
               .Append(") Tj ET\n");
    }

    public void DrawScaleBar50mm(double xMm, double yMm, double tickHeightMm = 3.0)
    {
        NumericGuards.EnsureFinite(xMm, nameof(xMm));
        NumericGuards.EnsureFinite(yMm, nameof(yMm));
        NumericGuards.EnsurePositive(tickHeightMm, nameof(tickHeightMm));

        DrawLine(new Point2D(xMm, yMm), new Point2D(xMm + 50.0, yMm));

        for (var offsetMm = 0; offsetMm <= 50; offsetMm += 10)
        {
            var isEndpoint = offsetMm == 0 || offsetMm == 50;
            var heightMm = isEndpoint ? tickHeightMm : tickHeightMm * 0.6;
            var tickX = xMm + offsetMm;
            DrawLine(new Point2D(tickX, yMm), new Point2D(tickX, yMm + heightMm));
        }

        DrawText("50mm (Scale 1:1)", xMm, yMm + tickHeightMm + 1.5, 8.0);
    }

    internal string BuildStreamContent() => _stream.ToString();

    private void AppendStrokeWidth(double strokeWidthMm)
    {
        _stream.Append(VectorPdfWriter.FormatMmAsPt(strokeWidthMm)).Append(" w\n");
    }

    private string SanitizeAndEscapePdfLiteral(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            char safeChar;
            if (ch == '\r' || ch == '\n' || ch == '\t')
            {
                safeChar = ' ';
            }
            else if (ch >= 0x20 && ch <= 0x7E)
            {
                safeChar = ch;
            }
            else
            {
                if (ch > 0x7E)
                {
                    HasNonAsciiSubstitutions = true;
                }
                safeChar = '?';
            }

            switch (safeChar)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '(':
                    sb.Append("\\(");
                    break;
                case ')':
                    sb.Append("\\)");
                    break;
                default:
                    sb.Append(safeChar);
                    break;
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// ISO 32000-1 準拠の PDF 1.4 ベクター文書を生成・保存する。
/// </summary>
public sealed class VectorPdfDocument
{
    private readonly List<PdfPageBuilder> _pages = [];

    public int PageCount => _pages.Count;

    public bool HasNonAsciiSubstitutions => _pages.Any(static p => p.HasNonAsciiSubstitutions);

    public PdfPageBuilder AddPage(PageSizeMm pageSize)
    {
        var builder = new PdfPageBuilder(pageSize);
        _pages.Add(builder);
        return builder;
    }

    public byte[] BuildBytes()
    {
        if (_pages.Count == 0)
        {
            throw new InvalidOperationException("Cannot build PDF document with zero pages.");
        }

        using var ms = new MemoryStream(8192);
        WriteAscii(ms, "%PDF-1.4\n");

        var totalObjects = 2 + _pages.Count * 2;
        var offsets = new long[totalObjects + 1];

        var kidsBuilder = new StringBuilder();
        for (var i = 0; i < _pages.Count; i++)
        {
            if (i > 0)
            {
                kidsBuilder.Append(' ');
            }

            var pageObjId = 3 + i * 2;
            kidsBuilder.Append(pageObjId).Append(" 0 R");
        }

        // Object 1: Catalog
        offsets[1] = ms.Position;
        WriteAscii(ms, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        // Object 2: Pages
        offsets[2] = ms.Position;
        WriteAscii(
            ms,
            string.Create(
                CultureInfo.InvariantCulture,
                $"2 0 obj\n<< /Type /Pages /Kids [{kidsBuilder}] /Count {_pages.Count} >>\nendobj\n"));

        // Page + Content objects
        for (var i = 0; i < _pages.Count; i++)
        {
            var page = _pages[i];
            var pageObjId = 3 + i * 2;
            var contentObjId = 4 + i * 2;

            var widthPt = VectorPdfWriter.FormatMmAsPt(page.PageSize.WidthMm);
            var heightPt = VectorPdfWriter.FormatMmAsPt(page.PageSize.HeightMm);

            offsets[pageObjId] = ms.Position;
            WriteAscii(
                ms,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{pageObjId} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {widthPt} {heightPt}] /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >> >> >> /Contents {contentObjId} 0 R >>\nendobj\n"));

            var streamText = page.BuildStreamContent();
            var streamBytes = Encoding.ASCII.GetBytes(streamText);

            offsets[contentObjId] = ms.Position;
            WriteAscii(
                ms,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{contentObjId} 0 obj\n<< /Length {streamBytes.Length} >>\nstream\n"));
            ms.Write(streamBytes, 0, streamBytes.Length);
            WriteAscii(ms, "endstream\nendobj\n");
        }

        var xrefOffset = ms.Position;
        WriteAscii(
            ms,
            string.Create(CultureInfo.InvariantCulture, $"xref\n0 {totalObjects + 1}\n"));
        WriteAscii(ms, "0000000000 65535 f \n");
        for (var objId = 1; objId <= totalObjects; objId++)
        {
            WriteAscii(
                ms,
                string.Create(CultureInfo.InvariantCulture, $"{offsets[objId]:D10} 00000 n \n"));
        }

        WriteAscii(
            ms,
            string.Create(
                CultureInfo.InvariantCulture,
                $"trailer\n<< /Size {totalObjects + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n"));

        return ms.ToArray();
    }

    public void Save(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var bytes = BuildBytes();
        VectorPdfWriter.WriteFileAtomically(outputPath, bytes);
    }

    private static void WriteAscii(Stream stream, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }
}

