using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace PartScanner.Services;

public sealed record InventoryRow(int Row, string Kast, string Lade, string Vak, string Categorie, string Type, string Behuizing, double? Aantal, string Opmerking);

public sealed class NewItem
{
    public string Kast = "", Lade = "", Vak = "", Categorie = "", Type = "", Behuizing = "", Opmerking = "";
    public double Aantal;
    public double? Prijs;
}

/// <summary>
/// Reads and writes Inventaris_onderdelen_*.xlsx with the Open XML SDK. Only plain value cells are touched;
/// the formula columns (D, K, L, M) that are pre-filled down to row 3001 stay as they are.
/// </summary>
public sealed class ExcelService(string path)
{
    public string Path { get; } = path;

    public IReadOnlyList<string> Categories { get; private set; } = [];
    public IReadOnlyList<string> Packages { get; private set; } = [];
    public IReadOnlyList<string> Kasten { get; private set; } = [];
    public IReadOnlyList<InventoryRow> Rows { get; private set; } = [];

    public void Load()
    {
        using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var doc = SpreadsheetDocument.Open(fs, false);
        var wb = doc.WorkbookPart!;
        var sst = wb.SharedStringTablePart?.SharedStringTable;

        var lijsten = Sheet(wb, "Lijsten");
        Categories = Column(lijsten, "A", sst).Skip(1).Where(v => v.Length > 0).Select(v => v.Trim()).Distinct().ToList();
        Packages = Column(lijsten, "B", sst).Skip(1).Where(v => v.Length > 0).Select(v => v.Trim()).Distinct().ToList();
        Kasten = Column(Sheet(wb, "Kasten"), "A", sst).Skip(1).Where(v => v.Length > 0).ToList();

        var inv = Sheet(wb, "Inventaris");
        var rows = new List<InventoryRow>();
        foreach (var row in inv.Descendants<Row>().Where(r => r.RowIndex! > 1))
        {
            string V(string col) => CellText(row.Elements<Cell>().FirstOrDefault(c => ColOf(c.CellReference!) == col), sst);
            var type = V("F");
            if (V("A").Length == 0 && type.Length == 0) continue;
            double? n = double.TryParse(V("H"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            rows.Add(new InventoryRow((int)row.RowIndex!.Value, V("A"), V("B"), V("C"), V("E"), type, V("G"), n, V("I")));
        }
        Rows = rows;
    }

    public InventoryRow? FindType(string type) =>
        Rows.FirstOrDefault(r => string.Equals(Norm(r.Type), Norm(type), StringComparison.OrdinalIgnoreCase));

    static string Norm(string s) => Regex.Replace(s, @"\s+", "");

    /// <summary>Thrown when Excel has the file open.</summary>
    public sealed class LockedException(string msg) : Exception(msg);

    /// <summary>Adds a new row (or adds to the Aantal of an existing row). Makes a timestamped backup first. Returns the row number.</summary>
    public int Save(NewItem item, int? existingRow)
    {
        var backupDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "backup");
        Directory.CreateDirectory(backupDir);
        FileStream fs;
        try { fs = new FileStream(Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new LockedException("Het Excel-bestand is geopend in Excel. Sluit het en probeer opnieuw."); }

        using (fs)
        {
            // backup from the locked stream so it matches exactly what we modify
            using (var b = File.Create(System.IO.Path.Combine(backupDir, $"{System.IO.Path.GetFileNameWithoutExtension(Path)}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx")))
                fs.CopyTo(b);
            fs.Position = 0;

            using var doc = SpreadsheetDocument.Open(fs, true);
            var wb = doc.WorkbookPart!;
            var sst = wb.SharedStringTablePart?.SharedStringTable;
            var wsPart = SheetPart(wb, "Inventaris");
            var data = wsPart.Worksheet.GetFirstChild<SheetData>()!;

            int rowNo;
            if (existingRow is int er)
            {
                rowNo = er;
                var row = GetRow(data, er);
                var cur = CellText(row.Elements<Cell>().FirstOrDefault(c => ColOf(c.CellReference!) == "H"), sst);
                double.TryParse(cur, NumberStyles.Float, CultureInfo.InvariantCulture, out var n);
                SetNumber(row, "H", n + item.Aantal);
            }
            else
            {
                rowNo = FirstFreeRow(data, sst);
                var row = GetRow(data, rowNo);
                SetText(row, "A", item.Kast);
                if (double.TryParse(item.Lade, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) SetNumber(row, "B", l); else SetText(row, "B", item.Lade);
                if (double.TryParse(item.Vak, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) SetNumber(row, "C", v); else SetText(row, "C", item.Vak);
                SetText(row, "E", item.Categorie);
                SetText(row, "F", item.Type);
                SetText(row, "G", item.Behuizing);
                SetNumber(row, "H", item.Aantal);
                SetText(row, "I", item.Opmerking);
                if (item.Prijs is double p) SetNumber(row, "J", p);

                // New category / package? Add it to Lijsten so Excel's dropdown validation accepts the row.
                AddToList(wb, sst, "A", item.Categorie);
                AddToList(wb, sst, "B", item.Behuizing);
            }

            // Let Excel recalculate all formulas (Locatie, Zoekveld, totals) when the file is opened.
            var calc = wb.Workbook.CalculationProperties ??= wb.Workbook.AppendChild(new CalculationProperties());
            calc.FullCalculationOnLoad = true;
            wb.Workbook.Save();
            wsPart.Worksheet.Save();
            return rowNo;
        }
    }

    /// <summary>Lijsten!A/B rows 2..60 feed the dropdowns (Lijsten!$A$2:$A$60). Appends value in the first empty cell if it isn't there yet.</summary>
    static void AddToList(WorkbookPart wb, SharedStringTable? sst, string col, string value)
    {
        value = value.Trim();
        if (value.Length == 0) return;
        var part = SheetPart(wb, "Lijsten");
        var data = part.Worksheet.GetFirstChild<SheetData>()!;
        string Get(int r) => CellText(data.Elements<Row>().FirstOrDefault(x => x.RowIndex == (uint)r)?.Elements<Cell>()
            .FirstOrDefault(c => ColOf(c.CellReference!) == col), sst).Trim();
        int free = 0;
        for (int r = 2; r <= 60; r++)
        {
            var v = Get(r);
            if (string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) return;
            if (v.Length == 0 && free == 0) free = r;
        }
        if (free == 0) return; // list full; the row is still written, Excel just flags it
        SetText(GetRow(data, free), col, value);
        part.Worksheet.Save();
    }

    static int FirstFreeRow(SheetData data, SharedStringTable? sst)
    {
        var used = new HashSet<uint>(data.Elements<Row>()
            .Where(r => r.Elements<Cell>().Any(c => ColOf(c.CellReference!) is "A" or "F" && CellText(c, sst).Length > 0))
            .Select(r => r.RowIndex!.Value));
        uint last = used.Count == 0 ? 1 : used.Max();
        // append after the last used row (keeps intentional gaps intact)
        if (last + 1 > 3001) throw new InvalidOperationException("Inventaris is vol tot rij 3001; de formules lopen niet verder.");
        return (int)last + 1;
    }

    // ---------- Open XML helpers ----------

    static WorksheetPart SheetPart(WorkbookPart wb, string name)
    {
        var sheet = wb.Workbook.Descendants<Sheet>().FirstOrDefault(s => s.Name == name)
                    ?? throw new InvalidDataException($"Tabblad '{name}' niet gevonden.");
        return (WorksheetPart)wb.GetPartById(sheet.Id!);
    }

    static Worksheet Sheet(WorkbookPart wb, string name) => SheetPart(wb, name).Worksheet;

    static IEnumerable<string> Column(Worksheet ws, string col, SharedStringTable? sst) =>
        ws.Descendants<Row>().Select(r => CellText(r.Elements<Cell>().FirstOrDefault(c => ColOf(c.CellReference!) == col), sst));

    static string ColOf(string cellRef) => new(cellRef.TakeWhile(char.IsLetter).ToArray());

    static string CellText(Cell? c, SharedStringTable? sst)
    {
        if (c == null) return "";
        if (c.DataType?.Value == CellValues.InlineString) return c.InlineString?.InnerText ?? "";
        var v = c.CellValue?.InnerText ?? "";
        if (c.DataType?.Value == CellValues.SharedString && sst != null && int.TryParse(v, out var i))
            return sst.ElementAt(i).InnerText;
        return v;
    }

    static Row GetRow(SheetData data, int rowNo)
    {
        var row = data.Elements<Row>().FirstOrDefault(r => r.RowIndex == (uint)rowNo);
        if (row != null) return row;
        row = new Row { RowIndex = (uint)rowNo };
        var after = data.Elements<Row>().LastOrDefault(r => r.RowIndex! < (uint)rowNo);
        if (after != null) data.InsertAfter(row, after); else data.PrependChild(row);
        return row;
    }

    static Cell GetCell(Row row, string col)
    {
        var refName = col + row.RowIndex;
        var cell = row.Elements<Cell>().FirstOrDefault(c => c.CellReference == refName);
        if (cell != null) return cell;
        cell = new Cell { CellReference = refName };
        var next = row.Elements<Cell>().FirstOrDefault(c => ColIndex(ColOf(c.CellReference!)) > ColIndex(col));
        if (next != null) row.InsertBefore(cell, next); else row.AppendChild(cell);
        return cell;
    }

    static int ColIndex(string col) => col.Aggregate(0, (a, ch) => a * 26 + (ch - 'A' + 1));

    static void SetText(Row row, string col, string value)
    {
        var c = GetCell(row, col);
        c.CellFormula = null;
        c.CellValue = null;
        if (string.IsNullOrEmpty(value)) { c.DataType = null; c.InlineString = null; return; }
        c.DataType = CellValues.InlineString;
        c.InlineString = new InlineString(new Text(value) { Space = SpaceProcessingModeValues.Preserve });
    }

    static void SetNumber(Row row, string col, double value)
    {
        var c = GetCell(row, col);
        c.CellFormula = null;
        c.InlineString = null;
        c.DataType = null;
        c.CellValue = new CellValue(value.ToString(CultureInfo.InvariantCulture));
    }
}
