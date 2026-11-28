using HanyOptics.Domain.Entities;
using HanyOptics.Domain.Enums;

namespace HanyOptics.BusinessLogic.Models;

// The prescription (الكشف) fields of one item, exactly as the forms post them. One class
// so the new-order wizard, the add-item page, the draft held in the session and the popup's
// الكشف button all carry the same set of fields instead of five hand-copied lists.
//
// Right*/Left* are the distance values and Pd the distance PD; the Near* fields are the
// reading values. AddPower is the single ADD figure for both eyes.
public class PrescriptionInput
{
    public decimal? RightSphere { get; set; }
    public decimal? RightCylinder { get; set; }
    public int? RightAxis { get; set; }
    public decimal? LeftSphere { get; set; }
    public decimal? LeftCylinder { get; set; }
    public int? LeftAxis { get; set; }

    public decimal? RightNearSphere { get; set; }
    public decimal? RightNearCylinder { get; set; }
    public int? RightNearAxis { get; set; }
    public decimal? LeftNearSphere { get; set; }
    public decimal? LeftNearCylinder { get; set; }
    public int? LeftNearAxis { get; set; }

    public decimal? AddPower { get; set; }
    public decimal? Pd { get; set; }
    public decimal? NearPd { get; set; }

    // What is saved for an item, as form values - the starting point of the popup's الكشف
    // dialog. An item with no prescription gives an empty form.
    public static PrescriptionInput From(Prescription? saved) => saved is null
        ? new PrescriptionInput()
        : new PrescriptionInput
        {
            RightSphere = saved.RightSphere,
            RightCylinder = saved.RightCylinder,
            RightAxis = saved.RightAxis,
            LeftSphere = saved.LeftSphere,
            LeftCylinder = saved.LeftCylinder,
            LeftAxis = saved.LeftAxis,
            RightNearSphere = saved.RightNearSphere,
            RightNearCylinder = saved.RightNearCylinder,
            RightNearAxis = saved.RightNearAxis,
            LeftNearSphere = saved.LeftNearSphere,
            LeftNearCylinder = saved.LeftNearCylinder,
            LeftNearAxis = saved.LeftNearAxis,
            AddPower = saved.AddPower,
            Pd = saved.Pd,
            NearPd = saved.NearPd
        };

    // True when nothing at all was written - saving that clears the item's prescription.
    public bool IsEmpty =>
        RightSphere is null && RightCylinder is null && RightAxis is null
        && LeftSphere is null && LeftCylinder is null && LeftAxis is null
        && RightNearSphere is null && RightNearCylinder is null && RightNearAxis is null
        && LeftNearSphere is null && LeftNearCylinder is null && LeftNearAxis is null
        && AddPower is null && Pd is null && NearPd is null;

    // Forgets every value. Used for a frame-only item, which has no lenses and so no
    // prescription, even if the form still carried values typed before the type was changed.
    public void Clear()
    {
        RightSphere = RightCylinder = LeftSphere = LeftCylinder = null;
        RightAxis = LeftAxis = null;
        RightNearSphere = RightNearCylinder = LeftNearSphere = LeftNearCylinder = null;
        RightNearAxis = LeftNearAxis = null;
        AddPower = Pd = NearPd = null;
    }

    // Copies the values over - used when a draft item is turned back into a form model
    // and when a validated form becomes a draft item.
    public void CopyFrom(PrescriptionInput other)
    {
        RightSphere = other.RightSphere;
        RightCylinder = other.RightCylinder;
        RightAxis = other.RightAxis;
        LeftSphere = other.LeftSphere;
        LeftCylinder = other.LeftCylinder;
        LeftAxis = other.LeftAxis;
        RightNearSphere = other.RightNearSphere;
        RightNearCylinder = other.RightNearCylinder;
        RightNearAxis = other.RightNearAxis;
        LeftNearSphere = other.LeftNearSphere;
        LeftNearCylinder = other.LeftNearCylinder;
        LeftNearAxis = other.LeftNearAxis;
        AddPower = other.AddPower;
        Pd = other.Pd;
        NearPd = other.NearPd;
    }

    // The type of glasses the figures point to, or null when they do not say:
    //   only far figures (Right*/Left* sphere, cylinder, axis)  -> distance
    //   only near figures (the six Near* values)                -> reading
    //   both rows written, or none                              -> null (the user picks)
    // Multifocal is never suggested, and ADD and PD do not count: far + ADD makes the form fill the
    // near row, so it lands in "both rows" and nothing is chosen - it could be multifocal.
    // The item form (order-item-form.js) applies the same rule on the screen.
    public string? SuggestedLensUse()
    {
        var far = RightSphere is not null || RightCylinder is not null || RightAxis is not null
               || LeftSphere is not null || LeftCylinder is not null || LeftAxis is not null;
        var near = RightNearSphere is not null || RightNearCylinder is not null || RightNearAxis is not null
                || LeftNearSphere is not null || LeftNearCylinder is not null || LeftNearAxis is not null;

        if (far && !near) return LensUses.Distance;
        if (near && !far) return LensUses.Reading;
        return null;
    }

    // Which eyes the prescription has figures for: right side only -> right, left only -> left,
    // both sides -> both, no side at all (empty, or only ADD / PD) -> null. A side is written when
    // any of its six values is filled (sphere, cylinder, axis, near sphere, near cylinder, near
    // axis); ADD and PD belong to both eyes, so they do not count. The same rule is written in SQL
    // in LensOrderService.OnlyEyeAsync (one side or null, for the lens box), sp_set_item_prescription and sp_add_lens_order_line
    // (P3h_OneEye.sql) - change them together.
    public string? WrittenEyes()
    {
        var right = RightSphere is not null || RightCylinder is not null || RightAxis is not null
                 || RightNearSphere is not null || RightNearCylinder is not null || RightNearAxis is not null;
        var left = LeftSphere is not null || LeftCylinder is not null || LeftAxis is not null
                || LeftNearSphere is not null || LeftNearCylinder is not null || LeftNearAxis is not null;

        if (right && left) return LensEyes.Both;
        if (right) return LensEyes.Right;
        if (left) return LensEyes.Left;
        return null;
    }

    // True when every one of the 15 values is the same (an empty prescription equals another
    // empty one). Decimals compare by value, so 1.5 and 1.50 are the same figure.
    public bool SameAs(PrescriptionInput other) =>
        RightSphere == other.RightSphere && RightCylinder == other.RightCylinder && RightAxis == other.RightAxis
        && LeftSphere == other.LeftSphere && LeftCylinder == other.LeftCylinder && LeftAxis == other.LeftAxis
        && RightNearSphere == other.RightNearSphere && RightNearCylinder == other.RightNearCylinder && RightNearAxis == other.RightNearAxis
        && LeftNearSphere == other.LeftNearSphere && LeftNearCylinder == other.LeftNearCylinder && LeftNearAxis == other.LeftNearAxis
        && AddPower == other.AddPower && Pd == other.Pd && NearPd == other.NearPd;

    // The prescription of an invoice: an invoice has one, so it is the one belonging to its
    // first item that has lenses and a prescription written. Null when no item has one yet.
    // This copy is a new object - changing it never touches the item.
    public static PrescriptionInput? OfInvoice(IEnumerable<OrderDraftItem> draftItems)
    {
        foreach (var item in draftItems)
        {
            if (item.ItemType == OrderItemType.FrameOnly || item.IsEmpty)
                continue;
            var copy = new PrescriptionInput();
            copy.CopyFrom(item);
            return copy;
        }
        return null;
    }

    // The same for an order already in the database: the lowest item id that is active, has
    // lenses and has a prescription saved.
    public static PrescriptionInput? OfInvoice(IEnumerable<OrderItem> orderItems)
    {
        foreach (var item in orderItems.OrderBy(i => i.ItemId))
        {
            if (item.Status != OrderItemStatus.Active || item.ItemType == OrderItemType.FrameOnly || item.Prescription is null)
                continue;
            var copy = From(item.Prescription);
            if (!copy.IsEmpty)
                return copy;
        }
        return null;
    }
}
