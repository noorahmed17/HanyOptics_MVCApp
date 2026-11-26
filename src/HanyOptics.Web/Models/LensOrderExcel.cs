using System.Globalization;
using ClosedXML.Excel;
using HanyOptics.BusinessLogic.Models;

namespace HanyOptics.Web.Models;

// The file sent to a lens company: SPH, CYL, ADD and the lens description, one row per ordered
// eye (right first, then left). Nothing else on purpose - no customer, no invoice number, no
// axis - the company asked for just these. ADD is filled only for multifocal lenses.
public static class LensOrderExcel
{
    public static byte[] Build(string supplierName, IReadOnlyList<LensPendingLine> lines)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("طلبية");
        sheet.RightToLeft = true;

        string[] headers = ["SPH", "CYL", "ADD", "وصف العدسات"];
        for (var c = 0; c < headers.Length; c++)
        {
            var cell = sheet.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
        }

        var row = 2;
        foreach (var line in lines)
        {
            var add = line.LensUse == LensUses.Multifocal ? line.AddPower : null;

            if (line.Eyes != LensEyes.Left)
                Write(sheet, row++, line.RightSphere, line.RightCylinder, add, line.LensDescription);
            if (line.Eyes != LensEyes.Right)
                Write(sheet, row++, line.LeftSphere, line.LeftCylinder, add, line.LensDescription);
        }

        sheet.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    // Signed, two decimals, as it is written on a prescription. Text on purpose: the lab reads
    // the sign, and a spreadsheet would drop the + of a positive number.
    private static string Power(decimal? value) => value switch
    {
        null => string.Empty,
        0m => "0.00",
        _ => (value > 0 ? "+" : "-") + Math.Abs(value.Value).ToString("0.00", CultureInfo.InvariantCulture)
    };

    private static void Write(IXLWorksheet sheet, int row, decimal? sphere, decimal? cylinder, decimal? add, string? description)
    {
        sheet.Cell(row, 1).Value = Power(sphere);
        sheet.Cell(row, 2).Value = Power(cylinder);
        sheet.Cell(row, 3).Value = Power(add);
        sheet.Cell(row, 4).Value = description ?? string.Empty;
    }

    public static string FileName(string supplierName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(supplierName.Where(ch => !invalid.Contains(ch)).ToArray()).Trim();
        if (safe.Length == 0)
            safe = "lens-order";
        return $"{safe}-{DateTime.Now:yyyy-MM-dd}.xlsx";
    }
}
