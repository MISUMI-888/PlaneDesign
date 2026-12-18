using System.Globalization;
using System.IO.Compression;
using System.Text;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Pdf;

public static class VectorPdfWriter
{
    public const double MmToPt = 72.0 / 25.4;
    public const double DefaultStrokeWidthMm = 0.35;

    public static readonly PageSizeMm A4Landscape = new(297.0, 210.0);
    public static readonly PageSizeMm A3Landscape = new(420.0, 297.0);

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

public sealed record ExtractedPdfSegment(Point2D StartMm, Point2D EndMm, double StrokeWidthMm);

public sealed record ExtractedPdfPage(
    double WidthMm,
    double HeightMm,
    IReadOnlyList<ExtractedPdfSegment> Segments,
    IReadOnlyList<string> Texts);

/// <summary>
/// PDF 1.4 コンテンツストリームの描画命令 (w, m, l, re, h, S, Tj 等) を解析し、
/// テスト検証用の mm 座標線分および文字列へ復元する。
/// </summary>
public static class PdfStreamCoordinateExtractor
{
    public static bool VerifyXrefTable(byte[] pdfBytes, out string? errorMessage)
    {
        if (pdfBytes is null)
        {
            errorMessage = "PDF byte array is null.";
            return false;
        }

        if (pdfBytes.Length < 16)
        {
            errorMessage = "PDF byte array is too short.";
            return false;
        }

        var latin1 = Encoding.Latin1.GetString(pdfBytes);
        if (!latin1.StartsWith("%PDF-", StringComparison.Ordinal))
        {
            errorMessage = "Missing '%PDF-' header.";
            return false;
        }

        var eofIdx = latin1.LastIndexOf("%%EOF", StringComparison.Ordinal);
        if (eofIdx < 0)
        {
            errorMessage = "Missing '%%EOF' marker.";
            return false;
        }

        var startxrefIdx = latin1.LastIndexOf("startxref", eofIdx, StringComparison.Ordinal);
        if (startxrefIdx < 0)
        {
            errorMessage = "Missing 'startxref' keyword.";
            return false;
        }

        var pos = startxrefIdx + "startxref".Length;
        SkipWhitespaceAndComments(latin1, ref pos);
        if (!TryReadNonNegativeInt(latin1, ref pos, out var xrefOffset))
        {
            errorMessage = "Invalid or missing xref offset after 'startxref'.";
            return false;
        }

        if (xrefOffset < 0 || xrefOffset >= startxrefIdx)
        {
            errorMessage = $"xref offset {xrefOffset} is out of valid range [0, {startxrefIdx}).";
            return false;
        }

        if (!MatchKeyword(latin1, xrefOffset, "xref"))
        {
            errorMessage = $"Bytes at startxref offset {xrefOffset} do not begin with 'xref'.";
            return false;
        }

        var p = xrefOffset + "xref".Length;
        SkipWhitespaceAndComments(latin1, ref p);

        var maxObjIdPlusOne = 0;
        var seenSections = 0;

        while (p < latin1.Length && !MatchKeyword(latin1, p, "trailer"))
        {
            if (!TryReadNonNegativeInt(latin1, ref p, out var firstObjId)
                || !SkipRequiredWhitespace(latin1, ref p)
                || !TryReadNonNegativeInt(latin1, ref p, out var entryCount))
            {
                errorMessage = $"Invalid xref subsection header near byte {p}.";
                return false;
            }

            if (p < latin1.Length && latin1[p] == '\r')
            {
                p++;
            }
            if (p < latin1.Length && latin1[p] == '\n')
            {
                p++;
            }
            else
            {
                errorMessage = $"Invalid EOL after xref subsection header for object {firstObjId}.";
                return false;
            }

            seenSections++;
            maxObjIdPlusOne = Math.Max(maxObjIdPlusOne, firstObjId + entryCount);

            for (var i = 0; i < entryCount; i++)
            {
                var objId = firstObjId + i;
                if (p + 20 > latin1.Length)
                {
                    errorMessage = $"Truncated 20-byte xref entry for object {objId}.";
                    return false;
                }

                var entry = latin1.AsSpan(p, 20);
                p += 20;

                if (entry[10] != ' ' || entry[16] != ' ')
                {
                    errorMessage = $"Malformed xref entry delimiters for object {objId}.";
                    return false;
                }

                if (!long.TryParse(entry[..10], NumberStyles.None, CultureInfo.InvariantCulture, out var objOffset)
                    || !int.TryParse(entry.Slice(11, 5), NumberStyles.None, CultureInfo.InvariantCulture, out var gen))
                {
                    errorMessage = $"Non-numeric offset or generation in xref entry for object {objId}.";
                    return false;
                }

                var flag = entry[17];
                if (flag != 'n' && flag != 'f')
                {
                    errorMessage = $"Invalid xref entry flag '{flag}' for object {objId}.";
                    return false;
                }

                var validEol = (entry[18] == ' ' && (entry[19] == '\n' || entry[19] == '\r'))
                    || (entry[18] == '\r' && entry[19] == '\n');
                if (!validEol)
                {
                    errorMessage = $"Invalid 2-byte EOL in xref entry for object {objId}.";
                    return false;
                }

                if (flag == 'n')
                {
                    if (objOffset < 0 || objOffset >= xrefOffset)
                    {
                        errorMessage = $"Object {objId} xref offset {objOffset} is outside [0, {xrefOffset}).";
                        return false;
                    }

                    if (!TryReadIndirectObjectHeader(latin1, (int)objOffset, out var actualId, out var actualGen, out _))
                    {
                        errorMessage = $"Object {objId} xref offset {objOffset} does not point to an indirect object header.";
                        return false;
                    }

                    if (actualId != objId || actualGen != gen)
                    {
                        errorMessage = $"Object {objId} {gen} xref offset {objOffset} pointed to '{actualId} {actualGen} obj'.";
                        return false;
                    }
                }
            }

            SkipWhitespaceAndComments(latin1, ref p);
        }

        if (seenSections == 0)
        {
            errorMessage = "xref table contains no subsections.";
            return false;
        }

        if (!MatchKeyword(latin1, p, "trailer"))
        {
            errorMessage = "Missing 'trailer' dictionary after xref table.";
            return false;
        }

        var trailerParser = new PdfValueParser(latin1, p + "trailer".Length);
        if (trailerParser.ReadValue() is not PdfDictionary trailerDict)
        {
            errorMessage = "Invalid 'trailer' dictionary.";
            return false;
        }

        if (!trailerDict.Entries.TryGetValue("Size", out var sizeVal) || sizeVal is not PdfNumber sizeNum)
        {
            errorMessage = "Trailer dictionary is missing numeric '/Size'.";
            return false;
        }

        if ((int)Math.Round(sizeNum.Value) < maxObjIdPlusOne)
        {
            errorMessage = $"Trailer /Size {(int)Math.Round(sizeNum.Value)} is smaller than xref entry count {maxObjIdPlusOne}.";
            return false;
        }

        if (!trailerDict.Entries.ContainsKey("Root"))
        {
            errorMessage = "Trailer dictionary is missing '/Root'.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static IReadOnlyList<ExtractedPdfPage> Extract(byte[] pdfBytes)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);

        if (pdfBytes.Length < 8)
        {
            throw new FormatException("Input is too short to be a valid PDF document.");
        }

        var latin1 = Encoding.Latin1.GetString(pdfBytes);
        if (!latin1.StartsWith("%PDF-", StringComparison.Ordinal))
        {
            throw new FormatException("Input does not start with '%PDF-' header.");
        }

        var objects = ParseIndirectObjects(pdfBytes, latin1);
        if (objects.Count == 0)
        {
            throw new FormatException("PDF contains no indirect objects.");
        }

        var pages = CollectOrderedPageObjects(objects);
        if (pages.Count == 0)
        {
            throw new FormatException("PDF contains no page objects.");
        }

        var result = new List<ExtractedPdfPage>(pages.Count);
        foreach (var pageEntry in pages)
        {
            var mediaBox = ResolveMediaBox(pageEntry.Dict, pageEntry.InheritedMediaBox, objects);
            var widthMm = (mediaBox.X1 - mediaBox.X0) * VectorPdfWriter.PtToMm;
            var heightMm = (mediaBox.Y1 - mediaBox.Y0) * VectorPdfWriter.PtToMm;

            var streamData = ResolvePageContentStream(pageEntry.Dict, objects);
            var (segments, texts) = ParseContentStream(streamData);
            result.Add(new ExtractedPdfPage(widthMm, heightMm, segments, texts));
        }

        return result;
    }

    private sealed record IndirectObject(
        int Id,
        int Generation,
        PdfValue Value,
        byte[]? StreamBytes);

    private sealed record PageEntry(
        PdfDictionary Dict,
        PdfArray? InheritedMediaBox);

    private readonly record struct MediaBoxRect(double X0, double Y0, double X1, double Y1);

    private abstract record PdfValue;
    private sealed record PdfNumber(double Value) : PdfValue;
    private sealed record PdfName(string Value) : PdfValue;
    private sealed record PdfString(string Value) : PdfValue;
    private sealed record PdfBool(bool Value) : PdfValue;
    private sealed record PdfNull() : PdfValue;
    private sealed record PdfRef(int ObjectId, int Generation) : PdfValue;
    private sealed record PdfArray(IReadOnlyList<PdfValue> Items) : PdfValue;
    private sealed record PdfDictionary(IReadOnlyDictionary<string, PdfValue> Entries) : PdfValue;
    private sealed record PdfKeyword(string Value) : PdfValue;

    private static Dictionary<int, IndirectObject> ParseIndirectObjects(byte[] rawBytes, string latin1)
    {
        var objects = new Dictionary<int, IndirectObject>();
        var pos = 0;
        var len = latin1.Length;

        while (pos < len)
        {
            SkipWhitespaceAndComments(latin1, ref pos);
            if (pos >= len)
            {
                break;
            }

            if (TryReadIndirectObjectHeader(latin1, pos, out var objId, out var gen, out var bodyStart))
            {
                var parser = new PdfValueParser(latin1, bodyStart);
                var value = parser.ReadValue();
                pos = parser.Position;
                byte[]? streamBytes = null;

                SkipWhitespaceAndComments(latin1, ref pos);
                if (value is PdfDictionary dict && MatchKeyword(latin1, pos, "stream"))
                {
                    pos += "stream".Length;
                    if (pos < len && latin1[pos] == '\r')
                    {
                        pos++;
                    }
                    if (pos < len && latin1[pos] == '\n')
                    {
                        pos++;
                    }
                    else
                    {
                        throw new FormatException($"Invalid EOL after 'stream' keyword in object {objId}.");
                    }

                    var streamLen = ResolveStreamLength(dict, latin1, pos, objects);
                    if (pos + streamLen > rawBytes.Length)
                    {
                        throw new FormatException($"Stream length {streamLen} exceeds EOF in object {objId}.");
                    }

                    streamBytes = new byte[streamLen];
                    Buffer.BlockCopy(rawBytes, pos, streamBytes, 0, streamLen);
                    pos += streamLen;

                    SkipWhitespaceAndComments(latin1, ref pos);
                    if (MatchKeyword(latin1, pos, "endstream"))
                    {
                        pos += "endstream".Length;
                    }
                }

                SkipWhitespaceAndComments(latin1, ref pos);
                if (MatchKeyword(latin1, pos, "endobj"))
                {
                    pos += "endobj".Length;
                }

                if (value is not null)
                {
                    objects[objId] = new IndirectObject(objId, gen, value, streamBytes);
                }

                continue;
            }

            // Advance past unrecognized top-level tokens (e.g., xref, trailer, startxref)
            while (pos < len && !IsWhitespace(latin1[pos]))
            {
                pos++;
            }
        }

        return objects;
    }

    private static int ResolveStreamLength(
        PdfDictionary dict,
        string latin1,
        int streamStart,
        IReadOnlyDictionary<int, IndirectObject> objects)
    {
        if (dict.Entries.TryGetValue("Length", out var lengthVal))
        {
            if (lengthVal is PdfNumber num)
            {
                return Math.Max(0, (int)Math.Round(num.Value));
            }

            if (lengthVal is PdfRef lengthRef
                && objects.TryGetValue(lengthRef.ObjectId, out var target)
                && target.Value is PdfNumber targetNum)
            {
                return Math.Max(0, (int)Math.Round(targetNum.Value));
            }
        }

        var endStreamIdx = latin1.IndexOf("endstream", streamStart, StringComparison.Ordinal);
        if (endStreamIdx < 0)
        {
            throw new FormatException("Unterminated PDF stream (missing 'endstream').");
        }

        var endPos = endStreamIdx;
        if (endPos > streamStart && latin1[endPos - 1] == '\n')
        {
            endPos--;
            if (endPos > streamStart && latin1[endPos - 1] == '\r')
            {
                endPos--;
            }
        }
        else if (endPos > streamStart && latin1[endPos - 1] == '\r')
        {
            endPos--;
        }

        return Math.Max(0, endPos - streamStart);
    }

    private static List<PageEntry> CollectOrderedPageObjects(IReadOnlyDictionary<int, IndirectObject> objects)
    {
        var pages = new List<PageEntry>();

        var catalog = objects.Values
            .Select(o => o.Value as PdfDictionary)
            .FirstOrDefault(d => d is not null
                && d.Entries.TryGetValue("Type", out var t)
                && t is PdfName n
                && n.Value == "Catalog");

        if (catalog is not null
            && catalog.Entries.TryGetValue("Pages", out var pagesVal)
            && ResolveValue(pagesVal, objects) is PdfDictionary rootPagesDict)
        {
            TraversePagesTree(rootPagesDict, inheritedMediaBox: null, objects, pages, new HashSet<int>());
        }

        if (pages.Count == 0)
        {
            foreach (var obj in objects.Values.OrderBy(o => o.Id))
            {
                if (obj.Value is PdfDictionary dict
                    && dict.Entries.TryGetValue("Type", out var typeVal)
                    && typeVal is PdfName typeName
                    && typeName.Value == "Page")
                {
                    pages.Add(new PageEntry(dict, null));
                }
            }
        }

        return pages;
    }

    private static void TraversePagesTree(
        PdfDictionary node,
        PdfArray? inheritedMediaBox,
        IReadOnlyDictionary<int, IndirectObject> objects,
        List<PageEntry> pages,
        HashSet<int> visitedRefs)
    {
        var currentMediaBox = node.Entries.TryGetValue("MediaBox", out var mbVal)
            && ResolveValue(mbVal, objects) is PdfArray mbArr
            ? mbArr
            : inheritedMediaBox;

        if (node.Entries.TryGetValue("Type", out var typeVal)
            && typeVal is PdfName typeName
            && typeName.Value == "Page")
        {
            pages.Add(new PageEntry(node, currentMediaBox));
            return;
        }

        if (!node.Entries.TryGetValue("Kids", out var kidsVal)
            || ResolveValue(kidsVal, objects) is not PdfArray kidsArr)
        {
            return;
        }

        foreach (var kid in kidsArr.Items)
        {
            if (kid is PdfRef kidRef && !visitedRefs.Add(kidRef.ObjectId))
            {
                continue;
            }

            if (ResolveValue(kid, objects) is PdfDictionary kidDict)
            {
                TraversePagesTree(kidDict, currentMediaBox, objects, pages, visitedRefs);
            }
        }
    }

    private static MediaBoxRect ResolveMediaBox(
        PdfDictionary pageDict,
        PdfArray? inheritedMediaBox,
        IReadOnlyDictionary<int, IndirectObject> objects)
    {
        var mediaBoxArray = pageDict.Entries.TryGetValue("MediaBox", out var mbVal)
            ? ResolveValue(mbVal, objects) as PdfArray
            : inheritedMediaBox;

        if (mediaBoxArray is null || mediaBoxArray.Items.Count != 4)
        {
            throw new FormatException("PDF page is missing a valid 4-element /MediaBox.");
        }

        var coords = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (ResolveValue(mediaBoxArray.Items[i], objects) is not PdfNumber num)
            {
                throw new FormatException("PDF /MediaBox contains non-numeric coordinate.");
            }
            coords[i] = num.Value;
        }

        return new MediaBoxRect(coords[0], coords[1], coords[2], coords[3]);
    }

    private static string ResolvePageContentStream(
        PdfDictionary pageDict,
        IReadOnlyDictionary<int, IndirectObject> objects)
    {
        if (!pageDict.Entries.TryGetValue("Contents", out var contentsVal))
        {
            return string.Empty;
        }

        var resolved = ResolveValue(contentsVal, objects);
        if (resolved is PdfArray array)
        {
            var sb = new StringBuilder();
            foreach (var item in array.Items)
            {
                if (item is PdfRef itemRef && objects.TryGetValue(itemRef.ObjectId, out var itemObj))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }
                    sb.Append(DecodeStreamObject(itemObj));
                }
            }

            return sb.ToString();
        }

        if (contentsVal is PdfRef singleRef && objects.TryGetValue(singleRef.ObjectId, out var singleObj))
        {
            return DecodeStreamObject(singleObj);
        }

        return string.Empty;
    }

    private static string DecodeStreamObject(IndirectObject obj)
    {
        if (obj.StreamBytes is null)
        {
            return string.Empty;
        }

        var bytes = obj.StreamBytes;
        if (obj.Value is PdfDictionary dict && dict.Entries.TryGetValue("Filter", out var filterVal))
        {
            var filterName = filterVal switch
            {
                PdfName n => n.Value,
                PdfArray a when a.Items.Count == 1 && a.Items[0] is PdfName n => n.Value,
                _ => null
            };

            if (filterName == "FlateDecode")
            {
                using var input = new MemoryStream(bytes);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                bytes = output.ToArray();
            }
            else if (filterName is not null)
            {
                throw new NotSupportedException($"Unsupported PDF stream filter '/{filterName}'.");
            }
        }

        return Encoding.Latin1.GetString(bytes);
    }

    private static PdfValue? ResolveValue(PdfValue value, IReadOnlyDictionary<int, IndirectObject> objects)
    {
        var current = value;
        var guard = 0;
        while (current is PdfRef r && guard++ < 16)
        {
            if (!objects.TryGetValue(r.ObjectId, out var target))
            {
                return null;
            }
            current = target.Value;
        }

        return current;
    }

    private readonly record struct CtmMatrix(double A, double B, double C, double D, double E, double F)
    {
        public static CtmMatrix Identity => new(1.0, 0.0, 0.0, 1.0, 0.0, 0.0);

        public double EffectiveStrokeScale => Math.Sqrt(Math.Abs(A * D - B * C));

        public CtmMatrix PreMultiply(CtmMatrix m) => new(
            m.A * A + m.B * C,
            m.A * B + m.B * D,
            m.C * A + m.D * C,
            m.C * B + m.D * D,
            m.E * A + m.F * C + E,
            m.E * B + m.F * D + F);

        public Point2D TransformPtToMm(double xPt, double yPt) => new(
            (xPt * A + yPt * C + E) * VectorPdfWriter.PtToMm,
            (xPt * B + yPt * D + F) * VectorPdfWriter.PtToMm);
    }

    private readonly record struct GraphicsState(double StrokeWidthMm, CtmMatrix Ctm);

    private static (IReadOnlyList<ExtractedPdfSegment> Segments, IReadOnlyList<string> Texts) ParseContentStream(string stream)
    {
        var segments = new List<ExtractedPdfSegment>();
        var texts = new List<string>();
        var operands = new List<PdfValue>();

        var stateStack = new Stack<GraphicsState>();
        var strokeWidthMm = 1.0 * VectorPdfWriter.PtToMm;
        var ctm = CtmMatrix.Identity;

        var pendingSegments = new List<(Point2D Start, Point2D End)>();
        Point2D? currentPoint = null;
        Point2D? subpathStart = null;

        var parser = new PdfValueParser(stream, 0);
        while (true)
        {
            var token = parser.ReadValue();
            if (token is null)
            {
                break;
            }

            if (token is not PdfKeyword op)
            {
                operands.Add(token);
                continue;
            }

            switch (op.Value)
            {
                case "q":
                    stateStack.Push(new GraphicsState(strokeWidthMm, ctm));
                    break;
                case "Q":
                    if (stateStack.Count > 0)
                    {
                        var restored = stateStack.Pop();
                        strokeWidthMm = restored.StrokeWidthMm;
                        ctm = restored.Ctm;
                    }
                    break;
                case "cm":
                    if (TryPopMatrix(operands, out var cmMatrix))
                    {
                        ctm = ctm.PreMultiply(cmMatrix);
                    }
                    break;
                case "w":
                    if (operands.Count >= 1 && operands[^1] is PdfNumber wNum)
                    {
                        strokeWidthMm = wNum.Value * ctm.EffectiveStrokeScale * VectorPdfWriter.PtToMm;
                    }
                    break;
                case "m":
                    if (TryPopPointMm(operands, ctm, out var movePt))
                    {
                        currentPoint = movePt;
                        subpathStart = movePt;
                    }
                    break;
                case "l":
                    if (TryPopPointMm(operands, ctm, out var linePt))
                    {
                        if (currentPoint.HasValue)
                        {
                            pendingSegments.Add((currentPoint.Value, linePt));
                        }
                        currentPoint = linePt;
                    }
                    break;
                case "c":
                    if (TryPopCubicBezierMm(operands, ctm, out var p1, out var p2, out var p3))
                    {
                        if (currentPoint.HasValue)
                        {
                            AppendCubicBezierSegments(currentPoint.Value, p1, p2, p3, pendingSegments, depth: 0);
                        }
                        currentPoint = p3;
                    }
                    break;
                case "v":
                    if (TryPopTwoPointsMm(operands, ctm, out var vp2, out var vp3))
                    {
                        if (currentPoint.HasValue)
                        {
                            AppendCubicBezierSegments(currentPoint.Value, currentPoint.Value, vp2, vp3, pendingSegments, depth: 0);
                        }
                        currentPoint = vp3;
                    }
                    break;
                case "y":
                    if (TryPopTwoPointsMm(operands, ctm, out var yp1, out var yp3))
                    {
                        if (currentPoint.HasValue)
                        {
                            AppendCubicBezierSegments(currentPoint.Value, yp1, yp3, yp3, pendingSegments, depth: 0);
                        }
                        currentPoint = yp3;
                    }
                    break;
                case "h":
                    if (currentPoint.HasValue && subpathStart.HasValue)
                    {
                        if (currentPoint.Value.DistanceTo(subpathStart.Value) > 1e-6)
                        {
                            pendingSegments.Add((currentPoint.Value, subpathStart.Value));
                        }
                        currentPoint = subpathStart.Value;
                    }
                    break;
                case "re":
                    if (TryPopRectCornersMm(operands, ctm, out var r0, out var r1, out var r2, out var r3))
                    {
                        pendingSegments.Add((r0, r1));
                        pendingSegments.Add((r1, r2));
                        pendingSegments.Add((r2, r3));
                        pendingSegments.Add((r3, r0));
                        currentPoint = r0;
                        subpathStart = r0;
                    }
                    break;
                case "S":
                case "B":
                case "B*":
                    FlushPendingSegments(pendingSegments, segments, strokeWidthMm);
                    currentPoint = null;
                    subpathStart = null;
                    break;
                case "s":
                case "b":
                case "b*":
                    if (currentPoint.HasValue && subpathStart.HasValue
                        && currentPoint.Value.DistanceTo(subpathStart.Value) > 1e-6)
                    {
                        pendingSegments.Add((currentPoint.Value, subpathStart.Value));
                    }
                    FlushPendingSegments(pendingSegments, segments, strokeWidthMm);
                    currentPoint = null;
                    subpathStart = null;
                    break;
                case "f":
                case "F":
                case "f*":
                case "n":
                    pendingSegments.Clear();
                    currentPoint = null;
                    subpathStart = null;
                    break;
                case "Tj":
                    if (operands.Count >= 1 && operands[^1] is PdfString str)
                    {
                        texts.Add(str.Value);
                    }
                    break;
                case "TJ":
                    if (operands.Count >= 1 && operands[^1] is PdfArray arr)
                    {
                        var sb = new StringBuilder();
                        foreach (var item in arr.Items)
                        {
                            if (item is PdfString s)
                            {
                                sb.Append(s.Value);
                            }
                        }
                        texts.Add(sb.ToString());
                    }
                    break;
            }

            operands.Clear();
        }

        return (segments, texts);
    }

    private static void AppendCubicBezierSegments(
        Point2D p0,
        Point2D p1,
        Point2D p2,
        Point2D p3,
        List<(Point2D Start, Point2D End)> output,
        int depth)
    {
        const double flatnessToleranceMm = 0.002;
        const int maxDepth = 8;

        var u1 = new Point2D((2.0 * p0.X + p3.X) / 3.0, (2.0 * p0.Y + p3.Y) / 3.0);
        var u2 = new Point2D((p0.X + 2.0 * p3.X) / 3.0, (p0.Y + 2.0 * p3.Y) / 3.0);
        var errorBound = 0.75 * Math.Max(p1.DistanceTo(u1), p2.DistanceTo(u2));

        if (depth >= maxDepth || errorBound <= flatnessToleranceMm)
        {
            if (p0.DistanceTo(p3) > 1e-9)
            {
                output.Add((p0, p3));
            }
            return;
        }

        var q01 = p0.MidpointTo(p1);
        var q12 = p1.MidpointTo(p2);
        var q23 = p2.MidpointTo(p3);
        var r012 = q01.MidpointTo(q12);
        var r123 = q12.MidpointTo(q23);
        var mid = r012.MidpointTo(r123);

        AppendCubicBezierSegments(p0, q01, r012, mid, output, depth + 1);
        AppendCubicBezierSegments(mid, r123, q23, p3, output, depth + 1);
    }

    private static void FlushPendingSegments(
        List<(Point2D Start, Point2D End)> pending,
        List<ExtractedPdfSegment> output,
        double strokeWidthMm)
    {
        foreach (var (start, end) in pending)
        {
            output.Add(new ExtractedPdfSegment(start, end, strokeWidthMm));
        }
        pending.Clear();
    }

    private static bool TryPopMatrix(List<PdfValue> operands, out CtmMatrix matrix)
    {
        if (operands.Count >= 6
            && operands[^6] is PdfNumber a
            && operands[^5] is PdfNumber b
            && operands[^4] is PdfNumber c
            && operands[^3] is PdfNumber d
            && operands[^2] is PdfNumber e
            && operands[^1] is PdfNumber f)
        {
            matrix = new CtmMatrix(a.Value, b.Value, c.Value, d.Value, e.Value, f.Value);
            return true;
        }

        matrix = default;
        return false;
    }

    private static bool TryPopPointMm(List<PdfValue> operands, CtmMatrix ctm, out Point2D point)
    {
        if (operands.Count >= 2
            && operands[^2] is PdfNumber xNum
            && operands[^1] is PdfNumber yNum)
        {
            point = ctm.TransformPtToMm(xNum.Value, yNum.Value);
            return true;
        }

        point = default;
        return false;
    }

    private static bool TryPopTwoPointsMm(
        List<PdfValue> operands,
        CtmMatrix ctm,
        out Point2D first,
        out Point2D second)
    {
        if (operands.Count >= 4
            && operands[^4] is PdfNumber x1
            && operands[^3] is PdfNumber y1
            && operands[^2] is PdfNumber x2
            && operands[^1] is PdfNumber y2)
        {
            first = ctm.TransformPtToMm(x1.Value, y1.Value);
            second = ctm.TransformPtToMm(x2.Value, y2.Value);
            return true;
        }

        first = default;
        second = default;
        return false;
    }

    private static bool TryPopCubicBezierMm(
        List<PdfValue> operands,
        CtmMatrix ctm,
        out Point2D p1,
        out Point2D p2,
        out Point2D p3)
    {
        if (operands.Count >= 6
            && operands[^6] is PdfNumber x1
            && operands[^5] is PdfNumber y1
            && operands[^4] is PdfNumber x2
            && operands[^3] is PdfNumber y2
            && operands[^2] is PdfNumber x3
            && operands[^1] is PdfNumber y3)
        {
            p1 = ctm.TransformPtToMm(x1.Value, y1.Value);
            p2 = ctm.TransformPtToMm(x2.Value, y2.Value);
            p3 = ctm.TransformPtToMm(x3.Value, y3.Value);
            return true;
        }

        p1 = default;
        p2 = default;
        p3 = default;
        return false;
    }

    private static bool TryPopRectCornersMm(
        List<PdfValue> operands,
        CtmMatrix ctm,
        out Point2D p0,
        out Point2D p1,
        out Point2D p2,
        out Point2D p3)
    {
        if (operands.Count >= 4
            && operands[^4] is PdfNumber xNum
            && operands[^3] is PdfNumber yNum
            && operands[^2] is PdfNumber wNum
            && operands[^1] is PdfNumber hNum)
        {
            var x = xNum.Value;
            var y = yNum.Value;
            var w = wNum.Value;
            var h = hNum.Value;
            p0 = ctm.TransformPtToMm(x, y);
            p1 = ctm.TransformPtToMm(x + w, y);
            p2 = ctm.TransformPtToMm(x + w, y + h);
            p3 = ctm.TransformPtToMm(x, y + h);
            return true;
        }

        p0 = p1 = p2 = p3 = default;
        return false;
    }

    private static bool TryReadIndirectObjectHeader(
        string text,
        int startPos,
        out int objId,
        out int gen,
        out int bodyStart)
    {
        objId = 0;
        gen = 0;
        bodyStart = startPos;

        var p = startPos;
        if (!TryReadNonNegativeInt(text, ref p, out objId))
        {
            return false;
        }

        if (!SkipRequiredWhitespace(text, ref p))
        {
            return false;
        }

        if (!TryReadNonNegativeInt(text, ref p, out gen))
        {
            return false;
        }

        if (!SkipRequiredWhitespace(text, ref p))
        {
            return false;
        }

        if (!MatchKeyword(text, p, "obj"))
        {
            return false;
        }

        bodyStart = p + "obj".Length;
        return true;
    }

    private static bool TryReadNonNegativeInt(string text, ref int pos, out int value)
    {
        var start = pos;
        while (pos < text.Length && text[pos] is >= '0' and <= '9')
        {
            pos++;
        }

        if (pos == start)
        {
            value = 0;
            return false;
        }

        return int.TryParse(text.AsSpan(start, pos - start), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool SkipRequiredWhitespace(string text, ref int pos)
    {
        var start = pos;
        SkipWhitespaceAndComments(text, ref pos);
        return pos > start;
    }

    private static void SkipWhitespaceAndComments(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            var ch = text[pos];
            if (IsWhitespace(ch))
            {
                pos++;
            }
            else if (ch == '%')
            {
                while (pos < text.Length && text[pos] != '\r' && text[pos] != '\n')
                {
                    pos++;
                }
            }
            else
            {
                break;
            }
        }
    }

    private static bool MatchKeyword(string text, int pos, string keyword)
    {
        if (pos + keyword.Length > text.Length)
        {
            return false;
        }

        if (!text.AsSpan(pos, keyword.Length).SequenceEqual(keyword.AsSpan()))
        {
            return false;
        }

        var after = pos + keyword.Length;
        return after == text.Length || IsDelimiterOrWhitespace(text[after]);
    }

    private static bool IsWhitespace(char ch) =>
        ch is '\0' or '\t' or '\n' or '\f' or '\r' or ' ';

    private static bool IsDelimiter(char ch) =>
        ch is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    private static bool IsDelimiterOrWhitespace(char ch) =>
        IsWhitespace(ch) || IsDelimiter(ch);

    private ref struct PdfValueParser
    {
        private readonly string _text;
        public int Position { get; private set; }

        public PdfValueParser(string text, int startPosition)
        {
            _text = text;
            Position = startPosition;
        }

        public PdfValue? ReadValue()
        {
            SkipWhitespaceAndComments();
            if (Position >= _text.Length)
            {
                return null;
            }

            var ch = _text[Position];
            switch (ch)
            {
                case '<':
                    if (Position + 1 < _text.Length && _text[Position + 1] == '<')
                    {
                        return ReadDictionary();
                    }
                    return ReadHexString();
                case '[':
                    return ReadArray();
                case '(':
                    return ReadLiteralString();
                case '/':
                    return ReadName();
            }

            var token = ReadBareToken();
            if (token.Length == 0)
            {
                return null;
            }

            if (token == "true")
            {
                return new PdfBool(true);
            }
            if (token == "false")
            {
                return new PdfBool(false);
            }
            if (token == "null")
            {
                return new PdfNull();
            }

            if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
            {
                var saved = Position;
                SkipWhitespaceAndComments();
                var nextToken = PeekBareToken(out var afterSecond);
                if (int.TryParse(nextToken, NumberStyles.None, CultureInfo.InvariantCulture, out var genVal))
                {
                    var posAfterGen = afterSecond;
                    SkipWhitespaceAndComments(ref posAfterGen);
                    if (posAfterGen < _text.Length && _text[posAfterGen] == 'R')
                    {
                        var afterR = posAfterGen + 1;
                        if (afterR == _text.Length || IsDelimiterOrWhitespace(_text[afterR]))
                        {
                            Position = afterR;
                            return new PdfRef(intVal, genVal);
                        }
                    }
                }

                Position = saved;
                return new PdfNumber(intVal);
            }

            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal)
                && double.IsFinite(dblVal))
            {
                return new PdfNumber(dblVal);
            }

            return new PdfKeyword(token);
        }

        private PdfDictionary ReadDictionary()
        {
            Position += 2; // <<
            var entries = new Dictionary<string, PdfValue>(StringComparer.Ordinal);

            while (true)
            {
                SkipWhitespaceAndComments();
                if (Position >= _text.Length)
                {
                    break;
                }

                if (_text[Position] == '>' && Position + 1 < _text.Length && _text[Position + 1] == '>')
                {
                    Position += 2;
                    break;
                }

                var keyToken = ReadValue();
                if (keyToken is not PdfName keyName)
                {
                    break;
                }

                var val = ReadValue();
                if (val is null)
                {
                    break;
                }

                entries[keyName.Value] = val;
            }

            return new PdfDictionary(entries);
        }

        private PdfArray ReadArray()
        {
            Position++; // [
            var items = new List<PdfValue>();

            while (true)
            {
                SkipWhitespaceAndComments();
                if (Position >= _text.Length)
                {
                    break;
                }

                if (_text[Position] == ']')
                {
                    Position++;
                    break;
                }

                var item = ReadValue();
                if (item is null)
                {
                    break;
                }

                items.Add(item);
            }

            return new PdfArray(items);
        }

        private PdfString ReadLiteralString()
        {
            Position++; // (
            var sb = new StringBuilder();
            var depth = 1;

            while (Position < _text.Length && depth > 0)
            {
                var ch = _text[Position++];
                if (ch == '(')
                {
                    depth++;
                    sb.Append('(');
                }
                else if (ch == ')')
                {
                    depth--;
                    if (depth > 0)
                    {
                        sb.Append(')');
                    }
                }
                else if (ch == '\\' && Position < _text.Length)
                {
                    var esc = _text[Position++];
                    switch (esc)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case '(': sb.Append('('); break;
                        case ')': sb.Append(')'); break;
                        case '\\': sb.Append('\\'); break;
                        case '\r':
                            if (Position < _text.Length && _text[Position] == '\n')
                            {
                                Position++;
                            }
                            break;
                        case '\n':
                            break;
                        case >= '0' and <= '7':
                            var octal = esc - '0';
                            for (var k = 0; k < 2 && Position < _text.Length; k++)
                            {
                                var next = _text[Position];
                                if (next is >= '0' and <= '7')
                                {
                                    octal = octal * 8 + (next - '0');
                                    Position++;
                                }
                                else
                                {
                                    break;
                                }
                            }
                            sb.Append((char)(octal & 0xFF));
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }

            return new PdfString(sb.ToString());
        }

        private PdfString ReadHexString()
        {
            Position++; // <
            var hex = new StringBuilder();
            while (Position < _text.Length)
            {
                var ch = _text[Position++];
                if (ch == '>')
                {
                    break;
                }
                if (!IsWhitespace(ch))
                {
                    hex.Append(ch);
                }
            }

            if (hex.Length % 2 == 1)
            {
                hex.Append('0');
            }

            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                if (byte.TryParse(hex.ToString(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                {
                    bytes[i] = b;
                }
            }

            return new PdfString(Encoding.Latin1.GetString(bytes));
        }

        private PdfName ReadName()
        {
            Position++; // /
            var start = Position;
            while (Position < _text.Length && !IsDelimiterOrWhitespace(_text[Position]))
            {
                Position++;
            }

            return new PdfName(_text[start..Position]);
        }

        private string ReadBareToken()
        {
            var start = Position;
            while (Position < _text.Length && !IsDelimiterOrWhitespace(_text[Position]))
            {
                Position++;
            }
            return _text[start..Position];
        }

        private string PeekBareToken(out int endPosition)
        {
            var p = Position;
            while (p < _text.Length && !IsDelimiterOrWhitespace(_text[p]))
            {
                p++;
            }
            endPosition = p;
            return _text[Position..p];
        }

        private void SkipWhitespaceAndComments()
        {
            var p = Position;
            SkipWhitespaceAndComments(ref p);
            Position = p;
        }

        private void SkipWhitespaceAndComments(ref int p)
        {
            while (p < _text.Length)
            {
                var ch = _text[p];
                if (IsWhitespace(ch))
                {
                    p++;
                }
                else if (ch == '%')
                {
                    while (p < _text.Length && _text[p] != '\r' && _text[p] != '\n')
                    {
                        p++;
                    }
                }
                else
                {
                    break;
                }
            }
        }
    }
}
