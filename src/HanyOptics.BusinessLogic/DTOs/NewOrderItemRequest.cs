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

    // «كل عين نوع مختلف»: the form posts the flag with the left eye's type. With the flag off
    // the left type is ignored (the box is disabled and posts nothing anyway); with it on the
    // left type is required, and one equal to the right one is stored as nothing at all (see
    // NewOrderService.ValidateItemAsync). LensDescription is then the RIGHT eye's type.
    public bool LensPerEye { get; set; }
    public string? LensDescriptionLeft { get; set; }

    public decimal? LensSellPrice { get; set; }

    public string? Notes { get; set; }

    public string SubmitAction { get; set; } = "add";
}
