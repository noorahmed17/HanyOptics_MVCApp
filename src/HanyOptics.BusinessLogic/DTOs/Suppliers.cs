namespace HanyOptics.BusinessLogic.Models;

// What a supplier sells, as suppliers.supplier_type stores it.
public static class SupplierTypes
{
    public const string Frames = "frames";
    public const string Lenses = "lenses";
}

// One row of vw_supplier_balances. BalanceDue is the view's own figure
// (invoices - returns - payments), never recomputed here.
public class SupplierBalance
{
    public int SupplierId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Phone { get; init; }
    public decimal TotalInvoiced { get; init; }
    public decimal TotalReturned { get; init; }
    public decimal TotalPaid { get; init; }
    public decimal BalanceDue { get; init; }
    public string SupplierType { get; init; } = SupplierTypes.Frames;
}

public class SupplierInvoiceOption
{
    public int PurchaseId { get; init; }
    public DateOnly PurchaseDate { get; init; }
    public decimal Amount { get; init; }
    public string? Notes { get; init; }

    // The balance the supplier printed on the invoice, and what this system made it when
    // the invoice was entered. Both null when the invoice carried no balance.
    public decimal? StatedBalance { get; init; }
    public decimal? SystemBalanceAtEntry { get; init; }
}

public static class SupplierLedgerKinds
{
    public const string Invoice = "invoice";
    public const string Return = "return";
    public const string Payment = "payment";
}

// One line of a supplier's account: a purchase invoice, goods sent back, or money paid
// (an expense row carrying the supplier's id).
public class SupplierLedgerEntry
{
    public DateTime Date { get; init; }
    public string Kind { get; init; } = SupplierLedgerKinds.Invoice;
    public decimal Amount { get; init; }
    public string? Note { get; init; }

    // A return tied to an invoice: that invoice's date, amount and note, so the history can
    // say which purchase the goods came back from. Null for everything else.
    public DateTime? FromInvoiceDate { get; init; }
    public decimal? FromInvoiceAmount { get; init; }
    public string? FromInvoiceNote { get; init; }

    // The row behind the line (purchase_id, return_id or expense_id), the invoice a return
    // is tied to, and the balance printed on an invoice - what the edit form starts from.
    public int Id { get; init; }
    public int? PurchaseId { get; init; }
    public decimal? StatedBalance { get; init; }

    // Whether the current user entered it, and whether that was today: the counter may fix
    // its own invoice or return on the day it entered it; the admin any of them.
    public bool Mine { get; init; }
    public bool EnteredToday { get; init; }
}

public class SupplierDetail
{
    public SupplierBalance Balance { get; init; } = new();
    public string? Notes { get; init; }
    // The invoices offered in the "from which invoice?" lists: the days the page shows, plus
    // any invoice a return shown in the history is tied to. Not the whole account.
    public IReadOnlyList<SupplierInvoiceOption> Invoices { get; init; } = [];

    // The latest invoice, of any age, that printed the supplier's balance: the balance check.
    public SupplierInvoiceOption? LastCheck { get; init; }

    // History covers only the last HistoryDays business days (the constant in SupplierService).
    public int HistoryDays { get; init; }
    public IReadOnlyList<SupplierLedgerEntry> History { get; init; } = [];
}

public class CreateSupplierRequest
{
    public string? Name { get; set; }
    public string? Phone { get; set; }
    public string? Notes { get; set; }
    public string? SupplierType { get; set; }
}

public class SupplierInvoiceRequest
{
    public int SupplierId { get; set; }
    public decimal? Amount { get; set; }
    public DateOnly? PurchaseDate { get; set; }
    public string? Notes { get; set; }
    public decimal? StatedBalance { get; set; }
}

public class SupplierReturnRequest
{
    public int SupplierId { get; set; }
    public decimal? Amount { get; set; }
    public int? PurchaseId { get; set; }
    public DateOnly? ReturnDate { get; set; }
    public string? Notes { get; set; }
}

public class SupplierPaymentRequest
{
    public int SupplierId { get; set; }
    public decimal? Amount { get; set; }
    public string FundingSource { get; set; } = FundingSources.Outside;
    public string PaymentMethod { get; set; } = PaymentMethods.Cash;
    public string? Notes { get; set; }
    // Admin only (the controller clears it for the counter). Empty = now, as on the expense form.
    public DateTime? PaidAt { get; set; }
}
// Fixing an invoice entered by mistake (sp_update_purchase_invoice). SupplierId is the
// supplier it belongs to - a different one from today's moves the invoice there.
public class UpdateSupplierInvoiceRequest : SupplierInvoiceRequest
{
    public int PurchaseId { get; set; }
    public string? Reason { get; set; }
}

// A return stays with its supplier (sp_update_purchase_return); SupplierId is only the page
// to go back to.
public class UpdateSupplierReturnRequest : SupplierReturnRequest
{
    public int ReturnId { get; set; }
    public string? Reason { get; set; }
}

// Deleting an invoice or a return entered by mistake. SupplierId is the page to go back to.
public class DeleteSupplierEntryRequest
{
    public int SupplierId { get; set; }
    public int EntryId { get; set; }
    public string? Reason { get; set; }
}