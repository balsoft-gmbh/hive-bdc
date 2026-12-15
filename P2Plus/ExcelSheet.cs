using System.Globalization;
using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A cell as the file stores it: its text, its number when it is one, and whether it holds an Excel error.</summary>
public sealed record ExcelCell(string Text, decimal? Number, bool IsError)
{
    public static readonly ExcelCell Empty = new("", null, false);
    public bool IsEmpty => Text.Length == 0 && !IsError;
}

/// <summary>The file cannot be read as an Excel sheet; code and message are safe to show.</summary>
public sealed class ExcelFileException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// One sheet of an .xlsx file. Only stored values are read: no formula is calculated, no link is followed. The size of
/// the unpacked file and the number of rows are limited, so a crafted file cannot fill the memory.
/// </summary>
public sealed class ExcelSheet
{
    public const long MaxUnpacked = 100L * 1024 * 1024;
    public const int MaxRows = 5000;

    private readonly SortedDictionary<int, Dictionary<string, ExcelCell>> _rows;

    private ExcelSheet(SortedDictionary<int, Dictionary<string, ExcelCell>> rows) => _rows = rows;

    public IEnumerable<int> Rows => _rows.Keys;

    public ExcelCell Cell(int row, string column)
        => _rows.TryGetValue(row, out var cells) && cells.TryGetValue(column, out var cell) ? cell : ExcelCell.Empty;

    public IReadOnlyDictionary<string, ExcelCell> Row(int row) => _rows.TryGetValue(row, out var cells) ? cells : new Dictionary<string, ExcelCell>();

    /// <summary>Reads the named sheet, or the first one when the name is empty.</summary>
    public static ExcelSheet Read(byte[] file, string sheetName = "", long maxUnpacked = MaxUnpacked)
    {
        if (file.Length >= 4 && file[0] == 0xD0 && file[1] == 0xCF && file[2] == 0x11 && file[3] == 0xE0)
            throw new ExcelFileException("excelProtected", "The file is password-protected or in the old .xls format; save it as .xlsx without a password.");
        CheckSize(file, maxUnpacked);
        try
        {
            using var ms = new MemoryStream(file, writable: false);
            using var doc = SpreadsheetDocument.Open(ms, false);
            var book = doc.WorkbookPart ?? throw NotExcel();
            var sheets = book.Workbook?.Sheets?.Elements<Sheet>().ToList() ?? [];
            var sheet = sheetName.Trim().Length == 0
                ? sheets.FirstOrDefault()
                : sheets.FirstOrDefault(s => string.Equals(s.Name?.Value?.Trim(), sheetName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (sheet?.Id?.Value is not { } id || book.GetPartById(id) is not WorksheetPart part)
                throw new ExcelFileException("excelNoSheet", sheetName.Trim().Length == 0 ? "The file has no sheet." : $"The file has no sheet {sheetName}.");
            var shared = book.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(TextOf).ToList() ?? [];
            return new ExcelSheet(ReadRows(part, shared));
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or FileFormatException or System.Xml.XmlException or KeyNotFoundException
            or ArgumentException or FormatException)
        {
            throw NotExcel();
        }
    }

    private static ExcelFileException NotExcel() => new("excelUnreadable", "The file is not a readable Excel file (.xlsx).");

    /// <summary>Unpacks every entry once and counts, because the sizes written in the file can be wrong.</summary>
    private static void CheckSize(byte[] file, long max)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(file, writable: false), ZipArchiveMode.Read);
            var buffer = new byte[81920];
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    if ((total += read) > max)
                        throw new ExcelFileException("excelTooBig", $"The unpacked Excel file is larger than {max / (1024 * 1024)} MB.");
            }
        }
        catch (InvalidDataException)
        {
            throw NotExcel();
        }
    }

    private static SortedDictionary<int, Dictionary<string, ExcelCell>> ReadRows(WorksheetPart part, List<string> shared)
    {
        var rows = new SortedDictionary<int, Dictionary<string, ExcelCell>>();
        using var reader = OpenXmlReader.Create(part);
        int number = 0;
        while (reader.Read())
        {
            if (reader.ElementType != typeof(Row) || !reader.IsStartElement) continue;
            var row = (Row)reader.LoadCurrentElement()!;
            number = row.RowIndex?.Value is { } index ? (int)index : number + 1;
            var cells = new Dictionary<string, ExcelCell>(StringComparer.Ordinal);
            int position = 0;
            foreach (var cell in row.Elements<Cell>())
            {
                string column = cell.CellReference?.Value is { } reference ? new string(reference.TakeWhile(char.IsAsciiLetter).ToArray()) : ColumnName(position);
                position = ColumnIndex(column) + 1;
                var value = Value(cell, shared);
                if (!value.IsEmpty) cells[column] = value;
            }
            if (cells.Count == 0) continue;
            rows[number] = cells;
            if (rows.Count > MaxRows) throw new ExcelFileException("excelTooManyRows", $"The sheet has more than {MaxRows} rows.");
        }
        return rows;
    }

    private static ExcelCell Value(Cell cell, List<string> shared)
    {
        string raw = cell.CellValue?.Text ?? "";
        var type = cell.DataType?.Value;
        if (type == CellValues.Error) return new ExcelCell(raw, null, true);
        if (type == CellValues.SharedString)
            return new ExcelCell(int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int i) && i < shared.Count ? shared[i].Trim() : "", null, false);
        if (type == CellValues.InlineString) return new ExcelCell(cell.InlineString is { } inline ? TextOf(inline).Trim() : "", null, false);
        if (type == CellValues.String || type == CellValues.Boolean || type == CellValues.Date) return new ExcelCell(raw.Trim(), null, false);
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? new ExcelCell(raw, number, false) : new ExcelCell(raw.Trim(), null, false);
    }

    /// <summary>The text of a string item without its phonetic reading.</summary>
    private static string TextOf(OpenXmlElement item)
        => string.Concat(item.Descendants<Text>().Where(t => !t.Ancestors<PhoneticRun>().Any()).Select(t => t.Text));

    private static int ColumnIndex(string name) => name.Aggregate(0, (sum, ch) => sum * 26 + (char.ToUpperInvariant(ch) - 'A' + 1)) - 1;

    private static string ColumnName(int index)
    {
        string name = "";
        for (int i = index + 1; i > 0; i = (i - 1) / 26) name = (char)('A' + (i - 1) % 26) + name;
        return name;
    }
}