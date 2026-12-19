using HanyOptics.Domain.Enums;

namespace HanyOptics.BusinessLogic.Models;

// An order being built in the wizard, held outside the database until the user finishes
// the last step. Nothing here exists in `orders`/`order_items` yet, so abandoning the
// wizard - pressing إلغاء, navigating away, or just closing the browser - leaves no trace.
//
// Serialized into the session, so it has to stay a plain data object: public settable
// properties only, no behaviour that depends on services.
public class OrderDraft
{
    public string? Phone { get; set; }

    // The customer's own name - identifies them across every order they've ever placed
    // (matched by phone in ResolveOrCreateCustomerAsync) and is what gets written back to
    // customers.name. Deliberately never touched by CustomerNameOnInvoice below: a phone
    // number belongs to one customer, but that customer's orders can each be for a
    // different named person (a family member, someone they're buying for), and typing
    // that person's name on this particular invoice must not rename the customer.
    // Null for a walk-in (Phone too): step 1 clears both, so the summaries never show them.
    public string? CustomerName { get; set; }

    // The name printed on this specific invoice (orders.customer_name), set on step 1. In
    // phone mode it starts out as CustomerName and can then differ from it; for a walk-in
    // it is the only name there is. Null means "not typed" - see InvoiceNameShown.
    public string? CustomerNameOnInvoice { get; set; }

    public bool IsWalkIn { get; set; }

    // The name that will be printed on the invoice, for the step 2/3 summaries. Mirrors what
    // CreateOrderAsync saves: the typed invoice name, else «زبون عابر» for a walk-in, else the
    // customer's own name.
    public string? InvoiceNameShown =>
        !string.IsNullOrWhiteSpace(CustomerNameOnInvoice) ? CustomerNameOnInvoice
        : IsWalkIn ? WalkInCustomer.Name
        : CustomerName;

    public string InvoiceNumber { get; set; } = string.Empty;
    public DeliveryType DeliveryType { get; set; } = DeliveryType.Normal;
    public int? DoctorId { get; set; }

    public List<OrderDraftItem> Items { get; set; } = new();

    public decimal TotalAmount => Items.Sum(i => i.ItemTotal);
    public decimal FrameTotal => Items.Sum(i => i.FrameAgreedPrice);
    public decimal LensTotal => Items.Sum(i => i.LensSellPrice);
}

public class OrderDraftItem : LensOrderInput
{
    // Identifies this item for the edit and remove buttons. The list index alone is not enough:
    // a second tab can remove or reorder items, and a stale page would then change the wrong
    // one. Drafts live only in the session (in memory), so none can predate this field.
    public Guid Key { get; set; } = Guid.NewGuid();

    public OrderItemType ItemType { get; set; }

    // Resolved from the barcode when the item is added, but the frame is NOT reserved
    // until the order is committed - see CommitDraftAsync.
    public int? FrameId { get; set; }
    public string? FrameBarcode { get; set; }
    public string? FrameLabel { get; set; }

    public decimal FrameAgreedPrice { get; set; }
    public string? ExternalFrameNotes { get; set; }

    public string? LensDescription { get; set; }

    // The left eye's type, only when it differs from LensDescription (then that one is the
    // right eye's). Null = both eyes use LensDescription.
    public string? LensDescriptionLeft { get; set; }

    public decimal LensSellPrice { get; set; }
    public decimal LensCostPrice { get; set; }

    // Shown back to the user in the item list only; the id above is what is saved.
    public string? LensSupplierName { get; set; }

    public string? Notes { get; set; }

    public decimal ItemTotal => FrameAgreedPrice + LensSellPrice;
}
