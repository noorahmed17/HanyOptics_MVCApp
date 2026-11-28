using System.Globalization;
using ClosedXML.Excel;
using HanyOptics.BusinessLogic.Models;

namespace HanyOptics.Web.Models;

// The file sent to a lens company, laid out like the shop's paper order: grouped by lens type,
// a title row with the type's name and under it one row per distinct power - SPH, CYL, ADD -
// with how many eyes need exactly that (العدد). Nothing else on purpose - no customer, no
// invoice number, no axis - the company asked for just these. ADD is filled only for
// multifocal lenses.
//
// Every ordered eye is one entry: the right eye with the item's type, the left eye with its own
// type when «كل عين نوع مختلف» was used (else the same one). A type with no description at all
// is grouped under a dash. Groups are in name order, powers in SPH, CYL, ADD order.
public static class LensOrderExcel
{
    private const int TitleChars = 46; // about what the four columns hold on one line

    private readonly record struct Eye(string Type, decimal? Sphere, decimal? Cylinder, decimal? Add);

    public static byte[] Build(string supplierName, IReadOnlyList<LensPendingLine> lines)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("طلبية");
        sheet.RightToLeft = true;

        string[] headers = ["SPH", "CYL", "ADD", "العدد"];
        for (var c = 0; c < headers.Length; c++)
        {
            var cell = sheet.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
        }

        var eyes = new List<Eye>();
        foreach (var line in lines)
        {
            var add = line.LensUse == LensUses.Multifocal ? line.AddPower : null;
            var right = TypeName(line.LensDescription);
            var left = TypeName(string.IsNullOrWhiteSpace(line.LensDescriptionLeft) ? line.LensDescription : line.LensDescriptionLeft);

            if (line.Eyes != LensEyes.Left)
                eyes.Add(new Eye(right, line.RightSphere, line.RightCylinder, add));
            if (line.Eyes != LensEyes.Right)
                eyes.Add(new Eye(left, line.LeftSphere, line.LeftCylinder, add));
        }

        var row = 2;
        foreach (var type in eyes.GroupBy(e => e.Type, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var title = sheet.Range(row, 1, row, 4);
            title.Merge();
            sheet.Cell(row, 1).Value = type.Key;
            title.Style.Font.Bold = true;
            title.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8EEF7");
            title.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            title.Style.Alignment.WrapText = true;
            sheet.Row(row).Height = 15 * Math.Max(1, (int)Math.Ceiling(type.Key.Length / (double)TitleChars));
            row++;

            var powers = type
                .GroupBy(e => (e.Sphere, e.Cylinder, e.Add))
                .OrderBy(g => g.Key.Sphere ?? decimal.MinValue)
                .ThenBy(g => g.Key.Cylinder ?? decimal.MinValue)
                .ThenBy(g => g.Key.Add ?? decimal.MinValue);
            foreach (var power in powers)
            {
                sheet.Cell(row, 1).Value = Power(power.Key.Sphere);
                sheet.Cell(row, 2).Value = Power(power.Key.Cylinder);
                sheet.Cell(row, 3).Value = Power(power.Key.Add);
                sheet.Cell(row, 4).Value = power.Count();
                row++;
            }

            row++; // a blank row between types
        }

        sheet.Column(1).Width = 14;
        sheet.Column(2).Width = 14;
        sheet.Column(3).Width = 14;
        sheet.Column(4).Width = 10;

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static string TypeName(string? description) =>
        string.IsNullOrWhiteSpace(description) ? "—" : description.Trim();

    // Signed, two decimals, as it is written on a prescription. Text on purpose: the lab reads
    // the sign, and a spreadsheet would drop the + of a positive number.
    private static string Power(decimal? value) => value switch
    {
        null => string.Empty,
        0m => "0.00",
        _ => (value > 0 ? "+" : "-") + Math.Abs(value.Value).ToString("0.00", CultureInfo.InvariantCulture)
    };

    public static string FileName(string supplierName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(supplierName.Where(ch => !invalid.Contains(ch)).ToArray()).Trim();
        if (safe.Length == 0)
            safe = "lens-order";
        return $"{safe}-{DateTime.Now:yyyy-MM-dd}.xlsx";
    }
}
