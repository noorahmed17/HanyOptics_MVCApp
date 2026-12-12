namespace HanyOptics.BusinessLogic.Models;

// The words the database stores. Kept in one place so the forms, the validation and the
// procedures' parameters cannot drift apart.
public static class LensUses
{
    public const string Distance = "distance";
    public const string Reading = "reading";
    public const string Multifocal = "multifocal";

    public static bool IsValid(string? value) => value is Distance or Reading or Multifocal;

    public static string Label(string? value) => value switch
    {
        Distance => "مسافات",
        Reading => "قراءة",
        Multifocal => "ملتي فوكال",
        _ => "—"
    };
}

public static class LensOrderStatuses
{
    public const string Order = "order";
    public const string Stock = "stock";
    public const string Phone = "phone";

    public static bool IsValid(string? value) => value is Order or Stock or Phone;

    public static string Label(string? value) => value switch
    {
        Order => "تُطلب من شركة",
        Stock => "من المخزن",
        Phone => "طُلبت هاتفيًا",
        _ => "—"
    };
}

// How an item's lens type reads wherever it is shown: one name for both eyes, or the right
// and the left one when «كل عين نوع مختلف» was used.
public static class LensDescriptions
{
    public static string Format(string? right, string? left) =>
        string.IsNullOrWhiteSpace(left) ? right ?? string.Empty : $"اليمين: {right} — اليسار: {left}";
}

public static class LensEyes
{
    public const string Both = "both";
    public const string Right = "right";
    public const string Left = "left";

    public static bool IsValid(string? value) => value is Both or Right or Left;

    public static string Label(string? value) => value switch
    {
        Both => "العينين",
        Right => "اليمين فقط",
        Left => "اليسار فقط",
        _ => "—"
    };

    // The eye taken from the shelf: the prescription has both sides but the company line is for
    // one eye (owner: the other lens comes from stock). Just a label - nothing is saved or ordered
    // for it. Null when there is nothing to say.
    public static string? OtherFromStock(string? lineEyes, PrescriptionInput? rx) =>
        rx?.WrittenEyes() == Both && (lineEyes == Right || lineEyes == Left)
            ? (lineEyes == Right ? "اليسار" : "اليمين")
            : null;
}

public static class LensLineKinds
{
    public const string Order = "order";
    public const string Reorder = "reorder";
    public const string Switch = "switch";

    public static string Label(string? value) => value switch
    {
        Order => "طلب",
        Reorder => "إعادة طلب",
        Switch => "تغيير الشركة",
        _ => "—"
    };
}

// What the counter chooses about the lenses of one item: what the glasses are for, whether
// they are ordered from a company, taken from the shelf or already ordered by phone, which
// eye is ordered, and the company. Rides on the item form (new order, add item) next to the
// prescription it belongs with.
public class LensOrderInput : PrescriptionInput
{
    public string? LensUse { get; set; }
    public string? LensOrderStatus { get; set; }
    public string? LensEyes { get; set; }
    public int? LensSupplierId { get; set; }

    public void CopyLensOrderFrom(LensOrderInput other)
    {
        LensUse = other.LensUse;
        LensOrderStatus = other.LensOrderStatus;
        LensEyes = other.LensEyes;
        LensSupplierId = other.LensSupplierId;
    }

    public void ClearLensOrder()
    {
        LensUse = LensOrderStatus = LensEyes = null;
        LensSupplierId = null;
    }
}

// The same limits sp_set_item_lens_order enforces, checked first so the user gets the
// message next to the box. The procedure stays the real guard.
public static class LensOrderRules
{
    public static Dictionary<string, string> Validate(LensOrderInput input, bool hasPrescription)
    {
        var errors = new Dictionary<string, string>();

        if (input.LensOrderStatus is not null && !LensOrderStatuses.IsValid(input.LensOrderStatus))
            errors[nameof(input.LensOrderStatus)] = "اختر حالة العدسات";

        if (input.LensUse is not null && !LensUses.IsValid(input.LensUse))
            errors[nameof(input.LensUse)] = "اختر نوع النظارة";

        if (input.LensEyes is not null && !LensEyes.IsValid(input.LensEyes))
            errors[nameof(input.LensEyes)] = "اختر العين";

        var status = input.LensOrderStatus;
        if (status is null || errors.Count > 0)
            return errors;

        // The type of glasses and the company are required when there is a prescription to
        // send, and the company is always required for an order already placed by phone.
        if (status != LensOrderStatuses.Stock && hasPrescription)
        {
            if (input.LensUse is null)
                errors[nameof(input.LensUse)] = "اختر نوع النظارة (مسافات / قراءة / ملتي فوكال)";
            if (input.LensSupplierId is null)
                errors[nameof(input.LensSupplierId)] = "اختر شركة العدسات";
        }
        else if (status == LensOrderStatuses.Phone && input.LensSupplierId is null)
        {
            errors[nameof(input.LensSupplierId)] = "اختر الشركة التي طُلبت منها العدسات هاتفيًا";
        }

        return errors;
    }

    // Whether the item's lens choice should be written at all. An item with no prescription
    // and no company has nothing to order or to record, so it is left exactly as it is.
    public static bool ShouldWrite(LensOrderInput input, bool hasPrescription) =>
        input.LensOrderStatus switch
        {
            null => false,
            LensOrderStatuses.Order => hasPrescription || input.LensSupplierId is not null,
            _ => true
        };
}

public record LensCompany(int SupplierId, string Name);

// One line of an item's lens order, as the popup shows it.
public class LensLineInfo
{
    public int LineId { get; init; }
    public int ItemId { get; init; }
    public int SupplierId { get; init; }
    public string SupplierName { get; init; } = string.Empty;
    public string Eyes { get; init; } = LensEyes.Both;
    public string Kind { get; init; } = LensLineKinds.Order;
    public string? Reason { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? SentAt { get; init; }
    public string? SentVia { get; init; }
    public DateTime? CancelledAt { get; init; }
    public string? CancelReason { get; init; }

    public bool IsPending => SentAt is null && CancelledAt is null;
    public bool IsSent => SentAt is not null && CancelledAt is null;
}

// What the popup knows about one item's lens order.
public class LensItemInfo
{
    public int ItemId { get; init; }
    public string? LensUse { get; init; }
    public string? Status { get; init; }
    public IReadOnlyList<LensLineInfo> Lines { get; init; } = [];

    public LensLineInfo? Pending => Lines.FirstOrDefault(l => l.IsPending);

    // The item's company: the waiting line, otherwise the latest one that was sent.
    public LensLineInfo? Live => Pending ?? Lines.Where(l => l.IsSent).OrderByDescending(l => l.LineId).FirstOrDefault();

    // Something was sent and nothing is waiting: the lenses are ordered, so from here the
    // only moves are a re-order or a change of company.
    public bool IsSettled => Pending is null && Lines.Any(l => l.IsSent);
}

// One row of the lens-orders page: a line that has not been sent yet.
public class LensPendingLine
{
    public int LineId { get; init; }
    public int ItemId { get; init; }
    public int OrderId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public string OrderStatus { get; init; } = string.Empty;
    public int SupplierId { get; init; }
    public string SupplierName { get; init; } = string.Empty;
    public string? SupplierPhone { get; init; }
    public string? LensDescription { get; init; }
    public string? LensDescriptionLeft { get; init; }
    public string? LensUse { get; init; }
    public string Eyes { get; init; } = LensEyes.Both;
    public string Kind { get; init; } = LensLineKinds.Order;
    public string? Reason { get; init; }
    public DateTime CreatedAt { get; init; }
    public bool HasPrescription { get; init; }
    public decimal? RightSphere { get; init; }
    public decimal? RightCylinder { get; init; }
    public int? RightAxis { get; init; }
    public decimal? LeftSphere { get; init; }
    public decimal? LeftCylinder { get; init; }
    public int? LeftAxis { get; init; }
    public decimal? AddPower { get; init; }
    public bool IsReady { get; init; }

    // What the file will say about this line, fingerprinted by the database.
    public string LineVersion { get; init; } = string.Empty;

    // The item's version, read before the rows: the page's change-company and remove
    // buttons send it back so a change made in between is refused.
    public string? ItemVersion { get; init; }

    public string Token => $"{LineId}:{LineVersion}";
}

public class LensCompanyGroup
{
    public int SupplierId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Phone { get; init; }
    public IReadOnlyList<LensPendingLine> Lines { get; init; } = [];
    public IReadOnlyList<LensPendingLine> ReadyLines => Lines.Where(l => l.IsReady).ToList();
}

// The refusal text is shown as it is, so it is written for staff.
public class LensExportOutcome
{
    public bool Succeeded { get; init; }
    public string? ErrorMessage { get; init; }
    public string SupplierName { get; init; } = string.Empty;
    public IReadOnlyList<LensPendingLine> Lines { get; init; } = [];

    public static LensExportOutcome Failure(string message) => new() { ErrorMessage = message };
}
