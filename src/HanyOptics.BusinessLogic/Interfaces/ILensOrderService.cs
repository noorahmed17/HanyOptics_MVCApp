using HanyOptics.BusinessLogic.Models;

namespace HanyOptics.BusinessLogic.Interfaces;

// Lens orders sent to the lens companies by hand: the choice made on each item, and the
// page that gathers what has not been sent yet, company by company.
//
// Every write on an existing item takes the version the user's page was drawn from
// (fn_item_version) and is refused when the item has changed since - the same rule as the
// prescription button. A missing version is refused too, never taken as "no check".
public interface ILensOrderService
{
    // Companies that sell lenses, for the pickers.
    Task<IReadOnlyList<LensCompany>> GetCompaniesAsync();

    // The company this lens description was last ordered from (cancelled lines do not
    // count), or null when it was never ordered or the description is empty. Used to
    // pre-pick the company when a lens description is chosen on the item form.
    Task<int?> SuggestSupplierAsync(string? lensDescription);

    // Each item of the order: type of glasses, status and lens-order lines, keyed by item id.
    // Read after GetItemVersionsAsync (see IOrderService) like the rest of the popup.
    Task<IReadOnlyDictionary<int, LensItemInfo>> GetItemInfosAsync(int orderId);

    // «طلب العدسات» in the item's popup: saved at once, in its own transaction.
    Task<OperationResult> SaveItemAsync(int orderId, int itemId, string? seenVersion, LensOrderInput input);

    // إعادة طلب (kind reorder) and تغيير الشركة بعد الإرسال (kind switch). The reason is
    // required for both.
    Task<OperationResult> AddLineAsync(int orderId, int itemId, string? seenVersion, string kind,
        string? lensUse, string? eyes, int? supplierId, string? reason);

    // The lens-orders page: lines not yet sent, grouped by company.
    Task<IReadOnlyList<LensCompanyGroup>> GetPendingAsync();

    // Moves a waiting line to another company, from the lens-orders page.
    Task<OperationResult> ChangeCompanyAsync(int orderId, int itemId, string? seenVersion, int supplierId);

    // Takes a waiting line off the order, with the reason.
    Task<OperationResult> RemoveLineAsync(int orderId, int itemId, string? seenVersion, int lineId, string? reason);

    // Checks that every token still matches a waiting, complete line of this company and
    // returns the lines the file is made from. Writes nothing.
    Task<LensExportOutcome> PrepareExportAsync(int supplierId, IReadOnlyList<string> tokens);

    // «تم الإرسال»: all of the lines or none.
    Task<OperationResult> MarkSentAsync(int supplierId, IReadOnlyList<string> tokens);
}
