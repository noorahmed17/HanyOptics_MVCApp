using System.Globalization;

namespace HanyOptics.BusinessLogic.Models;

// The one way a number is written on screen: Western digits, "," between thousands and "."
// before the piasters (2,025.40). A whole figure is written without decimals. ar-EG is not
// used for numbers: its two Arabic separators look like commas in the app's font, so 3.75
// read as 3,75. Scripts follow the same rule with formatNumber (wwwroot/js/ui.js).
//
// Display only. A value that is stored, posted or read back keeps using
// CultureInfo.InvariantCulture without a thousands separator.
public static class DisplayNumber
{
    // Money, and any quantity that can have a fraction: two places only when there are any.
    public static string Amount(decimal value)
    {
        var rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        return WithSign(rounded, rounded % 1 == 0 ? "N0" : "N2");
    }

    // A count or a page number.
    public static string Whole(decimal value) =>
        WithSign(Math.Round(value, 0, MidpointRounding.AwayFromZero), "N0");

    // The minus is spelled out, the same way everywhere, so it stays in front of the figure
    // inside right-to-left text.
    private static string WithSign(decimal value, string format) =>
        (value < 0 ? "− " : "") + Math.Abs(value).ToString(format, CultureInfo.InvariantCulture);
}
