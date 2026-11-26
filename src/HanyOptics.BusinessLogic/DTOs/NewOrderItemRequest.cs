using HanyOptics.Domain.Enums;

namespace HanyOptics.BusinessLogic.Models;

public class NewOrderItemRequest : LensOrderInput
{
    public int OrderId { get; set; }
    public int? DoctorId { get; set; }

    public string? CustomerNameOnInvoice { get; set; }

    // «نفس كشف الفاتورة»: the invoice has one prescription, so a new item takes it by default.
    // When ticked the server overwrites the posted figures with the invoice's own (the page
    // only shows them locked), so the figures posted with it are never trusted.
    public bool UseOrderPrescription { get; set; }

    public OrderItemType ItemType { get; set; } = OrderItemType.FrameLenses;
    public string? FrameBarcode { get; set; }
    public int? FrameId { get; set; }
    public decimal? FrameAgreedPrice { get; set; }

    public string? ExternalFrameNotes { get; set; }

    public string? LensDescription { get; set; }
    public decimal? LensSellPrice { get; set; }

    public string? Notes { get; set; }

    public string SubmitAction { get; set; } = "add";
}
