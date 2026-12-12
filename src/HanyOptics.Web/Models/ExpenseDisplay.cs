using System.Globalization;
using HanyOptics.BusinessLogic.Models;

namespace HanyOptics.Web.Models;

// How the expenses screens say things: labels and badge colours for the database's own
// values, and the money/time formats. Shared so حركة الدرج, المصروفات and التصحيحات
// cannot describe the same entry three different ways.
public static class ExpenseDisplay
{
    public static readonly CultureInfo ArEg = CultureInfo.GetCultureInfo("ar-EG");

    // Whole pounds as the rest of the app shows them; piasters only when there are any, so
    // a correction screen never hides the difference between 799.50 and 800.
    // ArEg above is for dates and month names only; numbers go through DisplayNumber.
    public static string Money(decimal value) => Number(value) + " ج";

    public static string Time(DateTime value) => value.ToString("h:mm tt", ArEg);

    public static string DateTimeShort(DateTime value) => value.ToString("d MMM، h:mm tt", ArEg);

    public static string DateShort(DateTime value) => value.ToString("d MMM yyyy", ArEg);

    public static string MonthName(int year, int month) =>
        new DateTime(year, month, 1).ToString("MMMM yyyy", ArEg);

    public static string DayLabel(DateOnly day) => day.ToString("dddd d MMMM", ArEg);

    public static string DayMonth(DateOnly day) => day.ToString("d MMMM", ArEg);

    // A figure that may go negative (a net, a loss), with the minus spelled out.
    public static string Signed(decimal value) => (value < 0 ? "− " : "") + Money(Math.Abs(value));

    // A figure without the currency: whole when it is whole, piasters when it has any - the
    // same rule as Money, so a table row and its total never disagree by a rounding.
    public static string Number(decimal value) => DisplayNumber.Amount(value);

    public static string Count(decimal value) => DisplayNumber.Whole(value);

    public static string Percent(decimal value) => Count(Math.Round(value)) + "٪";

    // vw_daily_close_orders lists an order's item types as "frame_lenses,frame_only".
    public static string ItemTypes(string? types) => string.IsNullOrWhiteSpace(types)
        ? "—"
        : string.Join("، ", types.Split(',').Select(t => t.Trim() switch
        {
            "frame_lenses" => "إطار وعدسات",
            "frame_only" => "إطار فقط",
            "lenses_replace" => "عدسات على إطار العميل",
            var other => other
        }));

    public static (string Css, string Label) Type(string entryType) => entryType switch
    {
        ExpenseEntryTypes.Expense => ("badge-exp", "مصروف"),
        ExpenseEntryTypes.OwnerDraw => ("badge-owner", "مسحوبات المالك"),
        ExpenseEntryTypes.Income => ("badge-income", "إيراد آخر"),
        _ => ("badge-user", entryType)
    };

    // Where the money came from, as one badge - the thing that decides whether the drawer
    // moved at all.
    public static (string Css, string Label) Source(ExpenseEntry e)
    {
        if (e.IsIncome)
            return e.PaymentMethod == PaymentMethods.Visa ? ("badge-visa", "فيزا") : ("badge-drawer", "الدرج");

        if (e.FundingSource == FundingSources.Drawer)
            return ("badge-drawer", "من الدرج");

        return ("badge-outside", e.PaymentMethod == PaymentMethods.Visa ? "من خارج الدرج · فيزا" : "من خارج الدرج");
    }

    public static string Method(string method) => method == PaymentMethods.Visa ? "فيزا" : "نقدي";

    public static string PaymentType(string type) => type switch
    {
        "deposit" => "عربون",
        "final" => "دفعة نهائية",
        "full" => "دفع كامل",
        "refund" => "استرداد",
        _ => type
    };

    public static (string Css, string Label) OrderStatus(string status) => status switch
    {
        "sold" => ("badge-sold", "قيد التجهيز"),
        "ready" => ("badge-ready", "جاهز للاستلام"),
        "delivered" => ("badge-delivered", "تم التسليم"),
        "cancelled" => ("badge-cancelled", "ملغي"),
        _ => ("badge-user", status)
    };

    public static (string Css, string Label) LedgerKind(string kind) => kind switch
    {
        SupplierLedgerKinds.Invoice => ("badge-exp", "فاتورة"),
        SupplierLedgerKinds.Return => ("badge-outside", "مرتجع"),
        SupplierLedgerKinds.Payment => ("badge-income", "دفعة"),
        _ => ("badge-user", kind)
    };
}
