using HanyOptics.BusinessLogic.Interfaces;
using HanyOptics.BusinessLogic.Models;
using HanyOptics.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HanyOptics.Web.Controllers.Orders;

[Authorize]
public class OrdersController : Controller
{
    private readonly IOrderService _orderService;
    private readonly INewOrderService _newOrderService;
    private readonly ILensOrderService _lensOrders;
    private readonly IOrderDraftStore _drafts;
    private readonly IPendingOrderEditsStore _pendingEdits;
    private readonly ILogger<OrdersController> _logger;

    public OrdersController(
        IOrderService orderService,
        INewOrderService newOrderService,
        ILensOrderService lensOrders,
        IOrderDraftStore drafts,
        IPendingOrderEditsStore pendingEdits,
        ILogger<OrdersController> logger)
    {
        _orderService = orderService;
        _newOrderService = newOrderService;
        _lensOrders = lensOrders;
        _drafts = drafts;
        _pendingEdits = pendingEdits;
        _logger = logger;
    }

    public async Task<IActionResult> Index(string? status, string? deliveryType, int? page)
    {
        var statusFilter = Enum.TryParse<OrderStatus>(status, ignoreCase: true, out var s) ? s : (OrderStatus?)null;
        var deliveryFilter = Enum.TryParse<DeliveryType>(deliveryType, ignoreCase: true, out var d) ? d : (DeliveryType?)null;
        var fromDate = DateTime.Now.AddDays(-4);

        ViewBag.StatusFilter = statusFilter;
        ViewBag.DeliveryFilter = deliveryFilter;

        var orders = await _orderService.GetOrderListAsync(
            statusFilter, deliveryFilter, fromDate: fromDate, page: page);
        return View(orders);
    }

    // ── Step 1: customer ──────────────────────────────────────────────
    // Nothing here touches the database. The order is assembled in a session-held draft
    // and only written when step 3 is submitted, so abandoning the wizard at any point -
    // إلغاء, navigating away, or closing the browser - leaves no order behind.
    [HttpGet]
    public async Task<IActionResult> New()
    {
        await PopulateDoctorsAsync(null);

        // Coming back here from step 2 ("رجوع") re-opens the draft for editing rather
        // than starting over.
        var draft = _drafts.Get();
        if (draft is null)
            return View(new NewOrderCustomerRequest());

        ViewData["OrderInProgress"] = true;
        await PopulateDoctorsAsync(draft.DoctorId);

        return View(new NewOrderCustomerRequest
        {
            Phone = draft.Phone,
            CustomerName = draft.CustomerName,
            IsWalkIn = draft.IsWalkIn,
            InvoiceNumber = draft.InvoiceNumber,
            DeliveryType = draft.DeliveryType,
            DoctorId = draft.DoctorId
        });
    }

    [HttpGet]
    public async Task<IActionResult> LookupCustomer(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return Json(new CustomerLookupResult { Found = false });

        return Json(await _newOrderService.LookupCustomerByPhoneAsync(phone));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> New(NewOrderCustomerRequest model)
    {
        await PopulateDoctorsAsync(model.DoctorId);

        if (!ModelState.IsValid)
            return View(model);

        // Reported now rather than after every item has been typed in. sp_create_order
        // re-checks this at commit time, which is what actually closes the race.
        if (await _newOrderService.IsInvoiceNumberTakenAsync(model.InvoiceNumber))
        {
            ModelState.AddModelError(nameof(model.InvoiceNumber), "رقم الفاتورة مستخدم من قبل — اختر رقمًا آخر");
            return View(model);
        }

        // Keep any items already entered if the user stepped back to edit the customer.
        var draft = _drafts.Get() ?? new OrderDraft();
        draft.Phone = model.Phone;
        draft.CustomerName = model.CustomerName;
        draft.IsWalkIn = model.IsWalkIn;
        draft.InvoiceNumber = model.InvoiceNumber;
        draft.DeliveryType = model.DeliveryType;
        draft.DoctorId = model.DoctorId;
        _drafts.Save(draft);

        return RedirectToAction(nameof(NewItem));
    }

    // ── Step 2: items + prescription ──────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> NewItem()
    {
        var draft = _drafts.Get();
        if (draft is null)
            return RedirectToAction(nameof(New));

        await PrepareItemStepAsync(draft);

        var request = new NewOrderItemRequest
        {
            DoctorId = draft.DoctorId,
            // Defaults to the customer's own name the first time step 2 is reached, but
            // once the counter has typed something here it must not be re-derived from
            // CustomerName on a later visit - it's a value in its own right from then on.
            // A walk-in starts empty instead: "زبون عابر" is never the name wanted on the
            // invoice, and a box left empty is still saved as زبون عابر (CreateOrderAsync).
            CustomerNameOnInvoice = draft.CustomerNameOnInvoice
        ?? (draft.IsWalkIn || WalkInCustomer.IsWalkInPhone(draft.Phone) ? null : draft.CustomerName)
        };

        // A new item takes the invoice's prescription (the form shows it as figures, locked).
        if (ViewBag.OrderRx is PrescriptionInput invoiceRx)
        {
            request.CopyFrom(invoiceRx);
            request.UseOrderPrescription = true;
        }

        return View(request);
    }

    [HttpGet]
    public async Task<IActionResult> LookupFrame(string barcode)
    {
        if (string.IsNullOrWhiteSpace(barcode))
            return Json(new FrameLookupResult { Found = false, Message = "أدخل باركود" });

        var result = await _newOrderService.LookupFrameByBarcodeAsync(barcode);
        if (!User.IsInRole(HanyOptics.BusinessLogic.Auth.Roles.Admin))
            result.CostPrice = 0;

        return Json(result);
    }

    // The lens box's list, re-asked as the user types (see site.js).
    [HttpGet]
    public async Task<IActionResult> SearchLenses(string? term) =>
        Json(await _newOrderService.GetLensSuggestionsAsync(term));

    // The company this lens was ordered from last time, so picking a lens type on the item
    // form also picks the company (the user can still change it). {supplierId: null} when
    // there is nothing to suggest.
    [HttpGet]
    public async Task<IActionResult> SuggestLensSupplier(string? description) =>
        Json(new { supplierId = await _lensOrders.SuggestSupplierAsync(description) });


    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> NewItem(NewOrderItemRequest model)
    {
        var draft = _drafts.Get();
        if (draft is null)
            return RedirectToAction(nameof(New));

        // The invoice name is edited on this step, so keep it on the draft either way.
        // Kept separate from draft.CustomerName - that field belongs to the customer
        // record (see OrderDraft), and this step must never overwrite it.
        draft.CustomerNameOnInvoice = model.CustomerNameOnInvoice;

        // «نفس كشف الفاتورة»: the figures come from the draft, never from what was posted.
        if (!ApplyInvoicePrescription(model, PrescriptionInput.OfInvoice(draft.Items)))
        {
            await PrepareItemStepAsync(draft);
            return View(model);
        }

        if (HasUnreadableValues())
        {
            await PrepareItemStepAsync(draft);
            return View(model);
        }

        var outcome = await SafeAsync(() => _newOrderService.ValidateItemAsync(model), "إضافة البند");
        if (outcome is null)
        {
            await PrepareItemStepAsync(draft);
            return View(model);
        }

        if (!outcome.Blank && !outcome.Valid)
        {
            foreach (var (field, message) in outcome.FieldErrors)
                ModelState.AddModelError(field, message);

            // An old prescription the item took from the invoice can fail the checks too; its
            // boxes are hidden here, so say where it can be corrected.
            if (model.UseOrderPrescription && model.ItemType != OrderItemType.FrameOnly)
                ExplainInheritedRxErrors(outcome.FieldErrors, "صحِّحه أولًا من البند الذي فيه الكشف (زر «تعديل»).");

            await PrepareItemStepAsync(draft);
            return View(model);
        }

        // The invoice has ONE prescription. The first one typed - here, while the lens items
        // already in the draft have none - goes to all of them, or the earlier items would stay
        // empty. Checked first, so a refusal leaves the draft as it was.
        if (outcome.Item is { } added && added.ItemType != OrderItemType.FrameOnly && !added.IsEmpty
            && PrescriptionInput.OfInvoice(draft.Items) is null)
        {
            var earlierLens = DraftOtherLensIndexes(draft, -1);
            var refusal = OthersCannotCarry(draft, earlierLens, added, "ثم اكتب هذا البند من جديد.");
            if (refusal is not null)
            {
                ModelState.AddModelError(string.Empty, refusal);
                await PrepareItemStepAsync(draft);
                return View(model);
            }

            GiveToOthers(draft, earlierLens, added);
        }

        if (outcome.Item is not null)
            draft.Items.Add(outcome.Item);

        _drafts.Save(draft);

        if (model.SubmitAction == "next")
        {
            if (draft.Items.Count == 0)
            {
                ModelState.AddModelError(string.Empty, "أضف بندًا واحدًا على الأقل قبل المتابعة");
                await PrepareItemStepAsync(draft);
                return View(model);
            }

            return RedirectToAction(nameof(NewPayment));
        }

        return RedirectToAction(nameof(NewItem));
    }

    // ── Correcting an item that is already in the draft ────────────────
    // Same promise as the rest of the wizard: this edits the draft held in the session and
    // touches nothing in the database. The order still comes into existence in one piece
    // when step 3 is submitted, so a correction made here is indistinguishable from having
    // typed the item correctly the first time.
    [HttpGet]
    public async Task<IActionResult> EditDraftItem(int index)
    {
        var draft = _drafts.Get();
        if (draft is null || index < 0 || index >= draft.Items.Count)
            return NotFound();

        ViewBag.ItemIndex = index;
        ViewBag.ItemKey = draft.Items[index].Key;
        ViewBag.OtherLensCount = DraftOtherLensIndexes(draft, index).Count;
        ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();
        return PartialView("_EditDraftItem", _newOrderService.ToRequest(draft.Items[index]));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditDraftItem(int index, Guid key, NewOrderItemRequest model)
    {
        var draft = _drafts.Get();
        if (draft is null)
            return NotFound();

        // The popup was drawn for a specific item. If another tab changed the list since, the
        // item at this position (or no item at all) is not the one the user was editing:
        // change nothing and show the list as it is now - the page reloads on this redirect.
        if (index < 0 || index >= draft.Items.Count || draft.Items[index].Key != key)
            return RedirectToAction(nameof(NewItem));

        ViewBag.ItemKey = key;

        // The invoice has ONE prescription: when this item's prescription is changed, every
        // other lens item in the draft gets the same one (see below).
        var otherLens = DraftOtherLensIndexes(draft, index);

        if (HasUnreadableValues())
        {
            ViewBag.ItemIndex = index;
            ViewBag.OtherLensCount = otherLens.Count;
            ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();
            return PartialView("_EditDraftItem", model);
        }

        // An item that was إطار فقط has no prescription of its own. Turned into a lens item with
        // the boxes left empty, it takes the invoice's one instead of staying empty. (A lens item
        // whose boxes were emptied is different: that is the prescription being deleted, and the
        // empty one goes to all.)
        var inherited = false;
        var typeSuggested = false;
        if (draft.Items[index].ItemType == OrderItemType.FrameOnly && model.ItemType != OrderItemType.FrameOnly && model.IsEmpty)
        {
            var invoiceRx = PrescriptionInput.OfInvoice(draft.Items.Where((_, i) => i != index).ToList());
            if (invoiceRx is not null)
            {
                model.CopyFrom(invoiceRx);
                // The boxes were empty, so the form's script had no figures to pick a type from.
                if (string.IsNullOrEmpty(model.LensUse))
                {
                    model.LensUse = invoiceRx.SuggestedLensUse();
                    typeSuggested = model.LensUse is not null;
                }
                ResetPrescriptionState();
                inherited = true;
            }
        }

        var outcome = await SafeAsync(() => _newOrderService.ValidateItemAsync(model), "تعديل البند");

        if (outcome is null || outcome.Blank || !outcome.Valid)
        {
            if (outcome is not null && !outcome.Blank)
            {
                foreach (var (field, message) in outcome.FieldErrors)
                {
                    // The figures in the boxes were copied from the invoice, not typed (see above):
                    // an error in them is explained once on top, below.
                    if (inherited && RxFieldKeys.Contains(field))
                        continue;
                    ModelState.AddModelError(field, message);
                }
            }
            else if (outcome is { Blank: true })
            {
                ModelState.AddModelError(string.Empty, "بيانات البند ناقصة");
            }

            // The copied figures must not stay in the redrawn boxes: posted again they would look
            // typed by hand ('inherited' would be false) and be handed to every lens item - putting
            // back an old prescription if the invoice's was corrected in another tab meanwhile.
            // Emptied, the next save inherits the invoice's CURRENT prescription again.
            if (inherited)
            {
                if (outcome is not null)
                    ExplainInheritedRxErrors(outcome.FieldErrors, "صحِّحه أولًا من البند الذي فيه الكشف (زر «تعديل»).");
                model.Clear();
                ResetPrescriptionState();
                // A type the SERVER filled in from those figures goes with them: the retry suggests
                // it again from the invoice's prescription as it is then (it may have changed to
                // near-only meanwhile). A type the user picked stays.
                if (typeSuggested)
                    model.LensUse = null;
                ViewBag.RxInheritHint = true;
            }

            ViewBag.ItemIndex = index;
            ViewBag.OtherLensCount = otherLens.Count;
            ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();
            return PartialView("_EditDraftItem", model);
        }

        // Only a change of the prescription itself is handed on: editing the price of an item
        // must never overwrite the others.
        var prescriptionChanged = !draft.Items[index].SameAs(outcome.Item!);
        var handOn = prescriptionChanged && !inherited && outcome.Item!.ItemType != OrderItemType.FrameOnly;

        // The other lens items must be able to carry the new prescription: an item that is to
        // be ordered from a company needs its type and company once it has a prescription.
        // Checked before anything is changed, so a refusal leaves the whole draft as it was.
        if (handOn)
        {
            var refusal = OthersCannotCarry(draft, otherLens, outcome.Item!, "ثم أعد الكشف.");
            if (refusal is not null)
            {
                ModelState.AddModelError(string.Empty, refusal);
                ViewBag.ItemIndex = index;
                ViewBag.OtherLensCount = otherLens.Count;
                ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();
                return PartialView("_EditDraftItem", model);
            }
        }

        // Replaced in place so the item keeps its position in the list - staff read these
        // in the order they entered them.
        draft.Items[index] = outcome.Item!;

        // The invoice has one prescription: the other lens items get the corrected one too.
        // Not when this item has turned into إطار فقط - that has no prescription to hand on.
        if (handOn)
            GiveToOthers(draft, otherLens, outcome.Item!);

        _drafts.Save(draft);

        return RedirectToAction(nameof(NewItem));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult RemoveDraftItem(int index, Guid key)
    {
        var draft = _drafts.Get();
        if (draft is null)
            return NotFound();

        // Stale page (the list changed in another tab): remove nothing, just show the list as
        // it is now so the user can see it and press again on the right item.
        if (index < 0 || index >= draft.Items.Count || draft.Items[index].Key != key)
            return RedirectToAction(nameof(NewItem));

        draft.Items.RemoveAt(index);
        _drafts.Save(draft);

        return RedirectToAction(nameof(NewItem));
    }

    // ── Step 3: payment, and the only point where anything is saved ────
    [HttpGet]
    public IActionResult NewPayment()
    {
        var draft = _drafts.Get();
        if (draft is null)
            return RedirectToAction(nameof(New));

        if (draft.Items.Count == 0)
            return RedirectToAction(nameof(NewItem));

        PreparePaymentStep(draft);
        return View(new NewOrderPaymentRequest());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> NewPayment(NewOrderPaymentRequest model)
    {
        var draft = _drafts.Get();
        if (draft is null)
            return RedirectToAction(nameof(New));

        if (model.Amount < 0)
            ModelState.AddModelError(nameof(model.Amount), "المبلغ غير صحيح");

        if (!ModelState.IsValid)
        {
            PreparePaymentStep(draft);
            return View(model);
        }

        var outcome = await SafeAsync(() => _newOrderService.CommitDraftAsync(draft, model), "تسجيل الطلب");
        if (outcome is null || !outcome.Succeeded)
        {
            if (outcome is not null)
                ModelState.AddModelError(string.Empty, outcome.ErrorMessage!);

            PreparePaymentStep(draft);
            return View(model);
        }

        // Saved - the draft has served its purpose.
        var invoiceNumber = draft.InvoiceNumber;
        _drafts.Clear();

        TempData["OrderCreated"] = $"تم تسجيل الطلب {Isolate(invoiceNumber)} بنجاح";
        return RedirectToAction(nameof(Index));
    }

    // Abandoning the wizard. Nothing was ever written, so this just throws the draft away.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Cancel()
    {
        _drafts.Clear();
        TempData["OrderCancelled"] = "تم إلغاء الطلب.";
        return RedirectToAction(nameof(Index));
    }

    // The other draft items that have lenses (everything but إطار فقط). They share the invoice's
    // one prescription. Whether this item itself has lenses is checked by the caller, because
    // an item can be turned from إطار فقط into a lens item by the very edit being saved.
    private static List<int> DraftOtherLensIndexes(OrderDraft draft, int index)
    {
        var others = new List<int>();
        for (var i = 0; i < draft.Items.Count; i++)
        {
            if (i != index && draft.Items[i].ItemType != OrderItemType.FrameOnly)
                others.Add(i);
        }
        return others;
    }

    // Whether every one of these draft lens items can carry `source`'s prescription: an item to
    // be ordered from a company needs its type of glasses and its company once it has one.
    // Returns the sentence to show when one cannot (null when all can), so the caller can refuse
    // before it changes anything.
    private static string? OthersCannotCarry(OrderDraft draft, List<int> others, PrescriptionInput source, string thenDo)
    {
        foreach (var other in others)
        {
            if (LensOrderRules.Validate(draft.Items[other], !source.IsEmpty).Count > 0)
                return $"البند رقم {other + 1} يحتاج إلى نوع النظارة والشركة قبل إضافة الكشف إليه — عدّله أولًا {thenDo}";
        }
        return null;
    }

    // Gives `source`'s prescription to these draft lens items. Each gets a new key, so a popup
    // drawn for it before this cannot save its old figures back (its page is stale).
    private static void GiveToOthers(OrderDraft draft, List<int> others, PrescriptionInput source)
    {
        foreach (var other in others)
        {
            var item = draft.Items[other];
            item.CopyFrom(source);
            item.Key = Guid.NewGuid();

            // Same rule as ValidateItemAsync: a one-sided prescription means that eye (a lens cannot
            // be ordered for a side with no figures); with both sides the item's own eye is left
            // alone - one eye from the company and the other from the shelf is an everyday case.
            if (item.LensOrderStatus is not null && item.LensOrderStatus != LensOrderStatuses.Stock
                && source.WrittenEyes() is var written && (written == LensEyes.Right || written == LensEyes.Left))
                item.LensEyes = written;
        }
    }

    // The item took the invoice's prescription and that prescription fails the checks (an old one
    // - a cylinder with no axis, say). Its boxes are hidden, so the messages beside them are not
    // seen: one sentence on top says what is wrong and where to correct it.
    private void ExplainInheritedRxErrors(IReadOnlyDictionary<string, string> fieldErrors, string whereToFix)
    {
        foreach (var key in RxFieldKeys)
        {
            if (fieldErrors.TryGetValue(key, out var message))
            {
                // The box's own message ends with an instruction to type into the (hidden) box.
                var what = message.Split(" — ")[0];
                ModelState.AddModelError(string.Empty, $"كشف الفاتورة نفسه فيه خطأ: {what} — {whereToFix}");
                return;
            }
        }
    }

    // The saved order has lens items but none with a prescription yet: the first prescription is
    // written once for the whole invoice from «كشف الفاتورة» in the order popup, which gives it to
    // every lens item together. Typed on the new item here it would reach that item only.
    private static bool PrescriptionComesFromInvoiceCard(IEnumerable<HanyOptics.Domain.Entities.OrderItem> items, PrescriptionInput? invoiceRx) =>
        invoiceRx is null
        && items.Any(i => i.Status == OrderItemStatus.Active && i.ItemType != OrderItemType.FrameOnly);

    // "item id : 16 hex characters" - one entry of the popup's list of items sharing a prescription.
    private static readonly System.Text.RegularExpressions.Regex SameItemPattern =
        new(@"^([0-9]{1,9}):([0-9A-F]{16})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Puts the invoice's prescription into a new item that asked for it («نفس كشف الفاتورة»).
    // Returns false - and the item must NOT be saved - when the invoice's prescription is no
    // longer the one the page showed (another tab edited or removed the item that carried it).
    // The form is then shown again with the current figures, so the user sees what changed
    // before saving anything.
    private bool ApplyInvoicePrescription(NewOrderItemRequest model, PrescriptionInput? invoiceRx, string? deletedMessage = null)
    {
        // إطار فقط has no prescription at all.
        if (model.ItemType == OrderItemType.FrameOnly)
            return true;

        // Same wording as the other «page is old» refusals.
        const string changed = "تغيّر كشف الفاتورة من شاشة أخرى — راجع الأرقام ثم احفظ من جديد.";

        // The invoice has ONE prescription and no item may carry another: once the invoice has
        // one, a new lens item takes it. A page drawn before that (no prescription yet, boxes
        // typed by hand) is refused and shown again with the invoice's figures.
        if (invoiceRx is not null && !(model.UseOrderPrescription && invoiceRx.SameAs(model)))
        {
            model.CopyFrom(invoiceRx);
            model.UseOrderPrescription = true;
            ResetPrescriptionState();
            ModelState.AddModelError(string.Empty, changed);
            return false;
        }

        if (!model.UseOrderPrescription)
            return true;

        if (invoiceRx is null)
        {
            // The prescription was deleted elsewhere: untick and empty the figures, so a
            // second press cannot save the deleted prescription into the new item.
            model.Clear();
            model.UseOrderPrescription = false;
            ResetPrescriptionState();
            ModelState.AddModelError(string.Empty,
                deletedMessage ?? "حُذف كشف الفاتورة من شاشة أخرى — اكتب كشف هذا البند إن لزم، ثم احفظ من جديد.");
            return false;
        }

        model.CopyFrom(invoiceRx);
        return true;
    }

    // Forgets what was posted for the prescription boxes (and the «نفس كشف الفاتورة» tick), so
    // the redrawn form shows the model's figures. Everything else the user typed - and its
    // errors - is left alone.
    private void ResetPrescriptionState()
    {
        foreach (var key in RxFieldKeys)
            ModelState.Remove(key);
        ModelState.Remove(nameof(NewOrderItemRequest.UseOrderPrescription));
    }

    // The fifteen prescription values, as the form posts them and as errors are keyed.
    private static readonly string[] RxFieldKeys =
    [
        nameof(PrescriptionInput.RightSphere), nameof(PrescriptionInput.RightCylinder), nameof(PrescriptionInput.RightAxis),
        nameof(PrescriptionInput.LeftSphere), nameof(PrescriptionInput.LeftCylinder), nameof(PrescriptionInput.LeftAxis),
        nameof(PrescriptionInput.RightNearSphere), nameof(PrescriptionInput.RightNearCylinder), nameof(PrescriptionInput.RightNearAxis),
        nameof(PrescriptionInput.LeftNearSphere), nameof(PrescriptionInput.LeftNearCylinder), nameof(PrescriptionInput.LeftNearAxis),
        nameof(PrescriptionInput.AddPower), nameof(PrescriptionInput.Pd), nameof(PrescriptionInput.NearPd)
    ];

    private async Task PrepareItemStepAsync(OrderDraft draft)
    {
        ViewBag.Draft = draft;
        ViewData["OrderInProgress"] = true;
        // The invoice has one prescription: when an item already carries it, the form offers
        // «نفس كشف الفاتورة» (see _ItemFormFields).
        ViewBag.OrderRx = PrescriptionInput.OfInvoice(draft.Items);
        await PopulateDoctorsAsync(draft.DoctorId);
        ViewBag.LensSuggestions = await _newOrderService.GetLensSuggestionsAsync();
        ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();
    }

    private void PreparePaymentStep(OrderDraft draft)
    {
        ViewBag.Draft = draft;
        ViewData["OrderInProgress"] = true;
    }

    // Backs the Orders/Index search box. Deliberately does not pass a fromDate - the
    // whole point is finding orders the default last-4-days view doesn't show, so a
    // matching order elsewhere in time still needs to turn up (and be selectable for
    // BulkUpdateStatus like any other row).
    [HttpGet]
    public async Task<IActionResult> SearchOrders(string term, string? status, string? deliveryType, int? page)
    {
        var statusFilter = Enum.TryParse<OrderStatus>(status, ignoreCase: true, out var s) ? s : (OrderStatus?)null;
        var deliveryFilter = Enum.TryParse<DeliveryType>(deliveryType, ignoreCase: true, out var d) ? d : (DeliveryType?)null;

        var orders = string.IsNullOrWhiteSpace(term)
            ? await _orderService.GetOrderListAsync(statusFilter, deliveryFilter, fromDate: DateTime.Now.AddDays(-4), page: page)
            : await _orderService.GetOrderListAsync(statusFilter, deliveryFilter, searchTerm: term, page: page);

        return PartialView("_OrdersTableRows", orders.Items);
    }

    // Row-selection toolbar on Orders/Index - applies one status change to every
    // checked order at once instead of opening each order's popup individually.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BulkUpdateStatus(int[] orderIds, OrderStatus newStatus, string? notes, string? status, string? deliveryType)
    {
        if (orderIds is not { Length: > 0 })
            return RedirectToAction(nameof(Index), new { status, deliveryType });
        
        var result = await _orderService.BulkUpdateStatusAsync(orderIds, newStatus, notes);

        if (result.Failures.Count == 0)
        {
            TempData["BulkStatusMessage"] = $"تم تحديث حالة {result.SuccessCount} طلب بنجاح";
        }
        else
        {
            var failureList = string.Join("، ", result.Failures.Select(f => $"{Isolate(f.InvoiceNumber)} ({f.ErrorMessage})"));
            TempData["StatusUpdateError"] = result.SuccessCount == 0
                ? $"تعذر تحديث أي طلب: {failureList}"
                : $"تم تحديث {result.SuccessCount} طلب، وتعذر تحديث: {failureList}";
        }

        return RedirectToAction(nameof(Index), new { status, deliveryType });
    }

    // ── Order detail popup (Orders/Index row click) ─────────────────────
    // The popup can hold several operations at once - a status change, a frame swap -
    // staged here in the session and left untouched until its outer "تأكيد" commits every
    // one of them together. Nothing any individual "confirm" button inside the popup does
    // reaches the database by itself; see ConfirmPendingEdits.
    //
    // Staging a change is done via AJAX (see stageEdit() in Index.cshtml): the browser
    // POSTs the form, gets this same partial back, and swaps it into the still-open popup
    // in place. Nothing here does a RedirectToAction - a redirect means a full page
    // navigation, which is exactly the "popup closes and reopens" flash this is meant to
    // avoid. Only ConfirmPendingEdits (the outer تأكيد) still redirects, because closing
    // the popup on a successful commit is the one point where that's actually wanted.
    [HttpGet]
    public async Task<IActionResult> Detail(int id) => await RenderOrderDetailAsync(id);

    [HttpPost]
    [ValidateAntiForgeryToken]
    // Handing an order over is usually the moment the rest of the money is collected, so
    // marking it تسليم offers to take that payment in the same step - كاش or فيزا - instead
    // of making it a second, separate, easily-forgotten action.
    //
    // The payment is staged BEFORE the status change so that when تأكيد commits them, the
    // money lands while the order is still editable. sp_add_payment refuses a cancelled
    // order and the app treats delivered as terminal, so the other order would fail.
    //
    // Collecting is optional: the shop does hand orders over on a promise to pay, and
    // sp_update_order_status permits delivering with a balance outstanding.
    public async Task<IActionResult> StageStatusChange(
        int orderId, OrderStatus newStatus, string? notes,
        bool collectPayment = false, PaymentMethod paymentMethod = PaymentMethod.Cash)
    {
        // Checked first, so a status that cannot be staged leaves whatever is already
        // staged - including an earlier تسليم + تحصيل payment - exactly as it was.
        var outcome = await SafeAsync(() => _orderService.BuildStatusChangeEditAsync(orderId, newStatus, notes), "تحديث حالة الطلب");
        if (outcome is not { Succeeded: true })
            return await RenderOrderDetailAsync(orderId, outcome?.ErrorMessage ?? "تعذر تحديث الحالة.");

        // A new status choice replaces the payment an earlier تسليم + تحصيل staged: either it
        // is collected again just below, or this time nothing is (تسليم without تحصيل, or
        // another status altogether). Payments entered by hand stay, and count as collected.
        var alreadyStaged = DropStagedCollection(orderId);

        if (newStatus == OrderStatus.Delivered && collectPayment)
        {
            var order = await _orderService.GetByIdAsync(orderId);
            var toCollect = (order?.RemainingAmount ?? 0) - alreadyStaged;

            if (order is not null && toCollect > 0)
            {
                var paymentOutcome = await SafeAsync(
                    () => _orderService.BuildPaymentEditAsync(
                        orderId, toCollect, paymentMethod, CollectOnDeliveryNote, alreadyStaged),
                    "تسجيل دفعة");

                // If the money cannot be staged, the status change is not staged either -
                // otherwise تأكيد would deliver the order and quietly leave the balance.
                if (paymentOutcome is not { Succeeded: true })
                    return await RenderOrderDetailAsync(orderId,
                        paymentOutcome?.ErrorMessage ?? "تعذر تسجيل الدفعة.");

                paymentOutcome.Edit!.IsDeliveryCollection = true;
                StageEdit(orderId, paymentOutcome.Edit);
            }
        }

        StageEdit(orderId, outcome.Edit!);
        return await RenderOrderDetailAsync(orderId);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    // Covers both reasons a frame gets replaced: the customer changed their mind (the old
    // frame is intact and goes back on the shelf) or it was damaged (written off).
    // newFrameId is left unset when the replacement is the customer's own frame, which is
    // how sp_swap_frame is told the item stops drawing on inventory.
    public async Task<IActionResult> StageFrameSwap(int orderId, int itemId, int? newFrameId, decimal newFrameAgreedPrice, bool returnOldFrameToStock, string? externalFrameNotes, string? notes)
    {
        var action = returnOldFrameToStock ? "تغيير الإطار" : "استبدال إطار تالف";

        var outcome = await SafeAsync(() => _orderService.BuildFrameSwapEditAsync(itemId, newFrameId, newFrameAgreedPrice, returnOldFrameToStock, externalFrameNotes, notes), action);
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تغيير الإطار.");
    }

    // For items with no inventory frame to begin with (استبدال عدسات, customer's own
    // external frame) - same "الإطار تالف" trigger, different SP underneath since
    // sp_swap_frame requires an existing frame_id to swap out.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StageFrameCompensation(int orderId, int itemId, int newFrameId, decimal newFrameAgreedPrice, string? notes)
    {
        var outcome = await SafeAsync(() => _orderService.BuildFrameCompensationEditAsync(itemId, newFrameId, newFrameAgreedPrice, notes), "تعيين إطار تعويضي");
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تعيين الإطار.");
    }

    // ── Adding an item to an order that already exists ──────────────────
    // Its own page rather than a popup modal: this is the full item form (frame lookup,
    // lens details, prescription), the same one the wizard uses. It also writes straight
    // away instead of joining the popup's staged edits - a whole item, with its
    // prescription, doesn't fit the shape of a PendingOrderEdit.
    [HttpGet]
    public async Task<IActionResult> AddItem(int id)
    {
        var order = await _orderService.GetByIdAsync(id);
        if (order is null)
            return NotFound();

        ViewBag.Order = order;
        ViewBag.LensSuggestions = await _newOrderService.GetLensSuggestionsAsync();
        ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();

        var request = new NewOrderItemRequest { DoctorId = order.DoctorId, CustomerNameOnInvoice = order.CustomerName };
        var invoiceRx = PrescriptionInput.OfInvoice(order.OrderItems);
        ViewBag.OrderRx = invoiceRx;
        ViewBag.RxFromInvoiceCard = PrescriptionComesFromInvoiceCard(order.OrderItems, invoiceRx);
        if (invoiceRx is not null)
        {
            request.CopyFrom(invoiceRx);
            request.UseOrderPrescription = true;
        }
        return View(request);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddItem(int id, NewOrderItemRequest model)
    {
        // One read of the order serves the check below and the redraw, so the form is never
        // drawn from a different state than the one it was checked against.
        var order = await _orderService.GetByIdAsync(id);
        if (order is null)
            return NotFound();

        // The invoice has one prescription: the figures come from the order in the database,
        // never from what was posted.
        var invoiceRx = PrescriptionInput.OfInvoice(order.OrderItems);

        // No prescription on the invoice yet but lens items waiting for one: the form has no
        // boxes then (see _ItemFormFields), so a prescription arriving here is an old or altered
        // page. Refused rather than saved on this item alone - the other lens items would stay
        // without it.
        var fromCard = PrescriptionComesFromInvoiceCard(order.OrderItems, invoiceRx);

        // When the invoice's prescription was deleted in another tab, the redrawn form has no
        // boxes either - so the message must not tell the user to type one here.
        var invoiceChanged = !ApplyInvoicePrescription(model, invoiceRx, fromCard
            ? "حُذف كشف الفاتورة من شاشة أخرى — احفظ البند من جديد، ثم اكتب الكشف من «كشف الفاتورة» في نافذة الطلب."
            : null);
        var rxRefused = !invoiceChanged && fromCard && model.ItemType != OrderItemType.FrameOnly && !model.IsEmpty;
        if (rxRefused)
            ModelState.AddModelError(string.Empty,
                "يُكتب الكشف مرة واحدة للفاتورة كلها — أضف البند بلا كشف، ثم اكتبه من «كشف الفاتورة» في نافذة الطلب.");

        var outcome = invoiceChanged || rxRefused || HasUnreadableValues()
            ? null
            : await SafeAsync(() => _newOrderService.AddItemToExistingOrderAsync(id, model), "إضافة البند");

        if (outcome is { Succeeded: true })
        {
            TempData["BulkStatusMessage"] = "تمت إضافة البند إلى الطلب بنجاح";
            return RedirectToAction(nameof(Index), new { openOrder = id });
        }

        if (outcome is not null)
        {
            foreach (var (field, message) in outcome.FieldErrors)
                ModelState.AddModelError(field, message);

            // An old prescription taken from the invoice can fail the checks; its boxes are
            // hidden here, so say where it can be corrected.
            if (model.UseOrderPrescription && model.ItemType != OrderItemType.FrameOnly)
                ExplainInheritedRxErrors(outcome.FieldErrors, "صحِّحه من «كشف الفاتورة» في نافذة الطلب.");

            if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage))
                ModelState.AddModelError(string.Empty, outcome.ErrorMessage);
        }

        ViewBag.Order = order;
        ViewBag.LensSuggestions = await _newOrderService.GetLensSuggestionsAsync();
        ViewBag.LensCompanies = await _lensOrders.GetCompaniesAsync();
        ViewBag.OrderRx = invoiceRx;
        ViewBag.RxFromInvoiceCard = fromCard;
        return View(model);
    }

    // Records a later instalment on an existing order - the customer coming back to settle
    // the rest. Staged like every other edit, so "paid the remainder and collected the
    // glasses" commits as one action alongside the status change.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StagePayment(int orderId, decimal amount, PaymentMethod paymentMethod, string? notes)
    {
        var staged = StagedTotal(orderId, PendingEditKind.Payment);
        var outcome = await SafeAsync(() => _orderService.BuildPaymentEditAsync(orderId, amount, paymentMethod, notes, staged), "تسجيل الدفعة");
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تسجيل الدفعة.");
    }

    // Money back to the customer - a cancelled order, or items cancelled out of one that
    // was already paid for. Staged like the rest, so cancelling the item and refunding what
    // it cost commit together instead of leaving the books half-corrected.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StageRefund(int orderId, decimal amount, PaymentMethod paymentMethod, string? notes)
    {
        var staged = StagedTotal(orderId, PendingEditKind.Refund);
        var outcome = await SafeAsync(() => _orderService.BuildRefundEditAsync(orderId, amount, paymentMethod, notes, staged), "تسجيل الاسترداد"); if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تسجيل الاسترداد.");
    }

    // Saves the invoice's prescription (كشف الفاتورة) from the popup to every lens item of the
    // order. Unlike the other popup forms this is NOT staged for the outer تأكيد: the
    // prescription is data the lab works from, and it is saved the moment the user presses حفظ,
    // in one transaction that first checks no item has changed since this popup was drawn
    // (versions). The reply is the popup again, redrawn from the database - with the error on
    // top when the save was refused.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SavePrescription(int orderId, int itemId, string? version, PrescriptionInput prescription,
        bool applyToSame, string? sameItems)
    {
        if (HasUnreadableValues())
            return await RenderOrderDetailAsync(orderId, PrescriptionRules.UnreadableNumberMessage);

        // The other lens items of the invoice: "itemId:version,itemId:version" from the page.
        // Anything that does not parse is treated as an old page - never guessed at.
        var same = new List<(int ItemId, string Version)>();
        if (applyToSame)
        {
            // Ticked but the list is missing or has an empty/odd entry: the page is old, so
            // nothing is saved - saving only this item would silently skip the others.
            if (string.IsNullOrWhiteSpace(sameItems))
                return await RenderOrderDetailAsync(orderId, "بيانات الصفحة قديمة. أغلق الطلب وافتحه من جديد ثم حاول مرة أخرى.");

            foreach (var part in sameItems.Split(','))
            {
                var m = SameItemPattern.Match(part.Trim());
                if (!m.Success)
                    return await RenderOrderDetailAsync(orderId, "بيانات الصفحة قديمة. أغلق الطلب وافتحه من جديد ثم حاول مرة أخرى.");
                same.Add((int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[2].Value));
            }
        }

        var outcome = await SafeAsync(() => _orderService.SavePrescriptionAsync(orderId, itemId, version, prescription, same), "حفظ الكشف");
        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر حفظ الكشف.");
    }

    // «طلب العدسات» of one item, from the popup: type of glasses, status, eye and company.
    // Saved at once like the prescription - the lab works from it - with the same check that
    // the item has not changed since this popup was drawn.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveLensOrder(int orderId, int itemId, string? version,
        string? lensUse, string? lensOrderStatus, string? lensEyes, int? lensSupplierId)
    {
        var input = new LensOrderInput
        {
            LensUse = CleanText(lensUse),
            LensOrderStatus = CleanText(lensOrderStatus),
            LensEyes = CleanText(lensEyes),
            LensSupplierId = lensSupplierId
        };

        var outcome = await SafeAsync(() => _lensOrders.SaveItemAsync(orderId, itemId, version, input), "حفظ طلب العدسات");
        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر حفظ طلب العدسات.");
    }

    // إعادة طلب (kind = reorder) or تغيير الشركة بعد الإرسال (kind = switch).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddLensOrderLine(int orderId, int itemId, string? version, string kind,
        string? lensUse, string? lensEyes, int? lensSupplierId, string? reason)
    {
        var outcome = await SafeAsync(
            () => _lensOrders.AddLineAsync(orderId, itemId, version, kind, CleanText(lensUse), CleanText(lensEyes), lensSupplierId, reason),
            "إضافة سطر لطلبية العدسات");
        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تسجيل طلب العدسات.");
    }

    // New lenses on an item that already has some. No barcode and no stock check - lenses
    // are not tracked as inventory - and no price either: تعديل الأسعار owns that, so a
    // price only ever moves from one place.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StageLensChange(int orderId, int itemId, string? lensDescription, bool lensPerEye, string? lensDescriptionLeft, decimal? lensSellPrice, string? notes)
    {
        var outcome = await SafeAsync(() => _orderService.BuildLensChangeEditAsync(itemId, lensDescription, lensPerEye, lensDescriptionLeft, lensSellPrice, notes), "تغيير العدسات");
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تغيير العدسات.");
    }

    // Corrects the invoice number shown at the top of the popup. Posted from the inline
    // edit on the title itself, not a modal - the response re-renders the whole popup like
    // every other stageEdit() form, so the corrected value (once تأكيد applies it) shows up
    // exactly where the plain text used to be.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StageInvoiceNumberChange(int orderId, string newInvoiceNumber, string? notes)
    {
        var outcome = await SafeAsync(() => _orderService.BuildInvoiceNumberEditAsync(orderId, newInvoiceNumber, notes), "تغيير رقم الفاتورة");
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تغيير رقم الفاتورة.");
    }

    // Corrects what an item was charged without changing what was sold. Either price may
    // be omitted, which leaves that side as it stands.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StagePriceChange(int orderId, int itemId, decimal? frameAgreedPrice, string? notes)
    {
        var outcome = await SafeAsync(() => _orderService.BuildPriceChangeEditAsync(itemId, frameAgreedPrice, notes), "تعديل سعر الإطار");
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر تعديل الأسعار.");
    }

    // Cancels a single item without touching the order's other items. The disposition
    // decides what happens to its frame - returned to stock, or written off as damaged.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StageItemCancellation(int orderId, int itemId, CancelledFrameDisposition disposition, string? notes)
    {
        var outcome = await SafeAsync(() => _orderService.BuildItemCancellationEditAsync(itemId, disposition, notes), "إلغاء البند");
        if (outcome is { Succeeded: true })
            StageEdit(orderId, outcome.Edit!);

        return await RenderOrderDetailAsync(orderId, outcome is { Succeeded: true } ? null : outcome?.ErrorMessage ?? "تعذر إلغاء البند.");
    }

    // Lets staff drop one staged operation before confirming the rest.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemovePendingEdit(int orderId, Guid editId)
    {
        var set = _pendingEdits.Get(orderId);
        if (set is not null)
        {
            set.Edits.RemoveAll(e => e.EditId == editId);
            _pendingEdits.Save(set);
        }

        return await RenderOrderDetailAsync(orderId);
    }

    // The popup's outer "تأكيد" - the only button that actually writes anything. Applies
    // every staged edit as one transaction and only then clears the pending set.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmPendingEdits(int orderId)
    {
        var edits = _pendingEdits.Get(orderId)?.Edits ?? new List<PendingOrderEdit>();

        var outcome = await SafeAsync(() => _orderService.CommitPendingEditsAsync(orderId, edits), "تأكيد التغييرات");
        if (outcome is { Succeeded: true })
        {
            _pendingEdits.Clear(orderId);
            return RedirectToAction(nameof(Index));
        }

        // Failure leaves the pending edits exactly as they were - nothing was applied,
        // so nothing about what's staged needs to change.
        TempData["StatusUpdateError"] = outcome?.ErrorMessage ?? "تعذر حفظ التغييرات.";
        return RedirectToAction(nameof(Index), new { openOrder = orderId });
    }

    private static string? CleanText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<IActionResult> RenderOrderDetailAsync(int orderId, string? error = null)
    {
        // The popup is always drawn from the database. Whatever a refused form left in
        // ModelState (the values the user typed) must not leak into the boxes of every
        // item's الكشف dialog, which all share the same field names.
        ModelState.Clear();

        // Versions first, order second: if something changes in between, the page ends up
        // holding an older version than its data, and a save from it is refused rather than
        // quietly overwriting that change.
        var itemVersions = await _orderService.GetItemVersionsAsync(orderId);
        var order = await _orderService.GetByIdAsync(orderId);
        if (order is null)
            return NotFound();

        var lensItems = await _lensOrders.GetItemInfosAsync(orderId);
        var lensCompanies = await _lensOrders.GetCompaniesAsync();

        var customer = await _newOrderService.GetCustomerAsync(order.CustomerId);
        var doctor = order.DoctorId.HasValue ? await _orderService.GetDoctorByIdAsync(order.DoctorId.Value) : null;
        var pendingEdits = _pendingEdits.Get(orderId)?.Edits ?? new List<PendingOrderEdit>();

        // Whichever frame an item actually charges for - the compensation frame if it was
        // assigned one, otherwise its own - is the one whose barcode is worth showing.
        var frameIds = order.OrderItems
            .Select(i => i.CompensationFrameId ?? i.FrameId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value);
        var frameBarcodes = await _orderService.GetFrameBarcodesAsync(frameIds);

        // The lens box in تغيير العدسات picks from the same list as the order form.
        ViewBag.LensSuggestions = await _newOrderService.GetLensSuggestionsAsync();
        ViewBag.PendingEditError = error;
        return PartialView("_OrderDetail", new OrderDetailViewModel(order, customer, doctor, pendingEdits, frameBarcodes, itemVersions, lensItems, lensCompanies));
    }

    // Staging a status change replaces any previously-staged status change (only one
    // final status makes sense at a time); staging a frame edit for an item replaces any
    // previously-staged edit for that same item, for the same reason.
    //
    // Payments and refunds are the exception. Part cash and part visa is two real
    // movements of money, and letting the second replace the first would drop money that
    // was actually taken (or handed back) from the books. Each one stays its own line, and
    // sp_add_payment still refuses the lot at تأكيد if together they go past what is owed.
    private void StageEdit(int orderId, PendingOrderEdit edit)
    {
        var set = _pendingEdits.Get(orderId);
        if (set is null || set.OrderId != orderId)
            set = new PendingOrderEditSet { OrderId = orderId };

        if (edit.Kind is not (PendingEditKind.Payment or PendingEditKind.Refund))
            set.Edits.RemoveAll(e => e.Kind == edit.Kind && e.ItemId == edit.ItemId);
        set.Edits.Add(edit);
        _pendingEdits.Save(set);
    }

    private const string CollectOnDeliveryNote = "تحصيل عند التسليم";


    // The total of the payments (or refunds) already waiting for تأكيد on this order.
    private decimal StagedTotal(int orderId, PendingEditKind kind)
    {
        var set = _pendingEdits.Get(orderId);
        if (set is null || set.OrderId != orderId)
            return 0;

        return set.Edits.Where(e => e.Kind == kind).Sum(e => e.PaymentAmount ?? 0);
    }

    // Drops the payment an earlier تسليم + تحصيل staged for this order, and returns the
    // total of the payments still staged, so the new collection only covers the rest.
    private decimal DropStagedCollection(int orderId)
    {
        var set = _pendingEdits.Get(orderId);
        if (set is null || set.OrderId != orderId)
            return 0;

        set.Edits.RemoveAll(e => e.Kind == PendingEditKind.Payment && e.IsDeliveryCollection);
        _pendingEdits.Save(set);
        return set.Edits.Where(e => e.Kind == PendingEditKind.Payment).Sum(e => e.PaymentAmount ?? 0);
    }

    private async Task PopulateDoctorsAsync(int? selectedDoctorId)
    {
        var doctors = await _newOrderService.GetDoctorsAsync();
        ViewBag.Doctors = new SelectListWithSelection(doctors, selectedDoctorId);
    }

    // An invoice number like "150-999-45" is digits and hyphens only - all weak or neutral
    // under the Unicode bidi algorithm - so dropping one into an Arabic (right-to-left)
    // sentence lets the surrounding direction reorder its groups, and it renders on screen
    // as "45-999-150". Measured in the browser: without isolation the three groups land at
    // x=1093/1061/1038 (backwards); with it, 1038/1070/1102 (correct).
    //
    // Views avoid this by wrapping the number in <bdi>. These messages cannot: they travel
    // through TempData as plain text and are HTML-encoded when rendered, so a tag would
    // show up literally. The isolation therefore has to be characters - which is what <bdi>
    // amounts to anyway.
    //
    // Built from code points rather than written literally because both characters are
    // invisible, and unseen bidi controls in a string literal make source read differently
    // from how it runs.
    private const char LeftToRightIsolate = (char)0x2066;
    private const char PopDirectionalIsolate = (char)0x2069;

    private static string Isolate(string text) => LeftToRightIsolate + text + PopDirectionalIsolate;

    // A number the form could not read (letters typed in a number box, say) reaches the
    // action as null - which every service would then take for "nothing typed" and save as
    // blank. So a posted value that failed to bind refuses the whole post instead; the form
    // is shown again with the message next to the box. Missing-field errors (nothing was
    // posted) are not this - only values the user actually typed.
    private bool HasUnreadableValues()
    {
        var unreadable = ModelState
            .Where(e => e.Value is { Errors.Count: > 0 } && !string.IsNullOrEmpty(e.Value.AttemptedValue))
            .Select(e => e.Key)
            .ToList();

        foreach (var key in unreadable)
        {
            ModelState[key]!.Errors.Clear();
            ModelState.AddModelError(key, PrescriptionRules.UnreadableNumberMessage);
        }

        return unreadable.Count > 0;
    }

    // Last line of defense: nothing this controller does should ever let a raw
    // exception (SQL errors, timeouts, etc.) reach the user as the framework's
    // developer/500 error page. Every wizard-writing call goes through this.
    private async Task<T?> SafeAsync<T>(Func<Task<T>> operation, string actionDescription) where T : class
    {
        try
        {
            return await operation();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during {Action} in the new-order wizard", actionDescription);
            ModelState.AddModelError(string.Empty, $"حدث خطأ غير متوقع أثناء {actionDescription} — حاول مرة أخرى");
            return null;
        }
    }
}

// Small helper so the view can render a <select> without pulling MVC's
// SelectListItem machinery into the DTOs themselves.
public record SelectListWithSelection(IReadOnlyList<HanyOptics.Domain.Entities.Doctor> Doctors, int? SelectedId);

public record OrderDetailViewModel(
    HanyOptics.Domain.Entities.Order Order,
    HanyOptics.Domain.Entities.Customer? Customer,
    HanyOptics.Domain.Entities.Doctor? Doctor,
    IReadOnlyList<PendingOrderEdit> PendingEdits,
    IReadOnlyDictionary<int, string> FrameBarcodes,
    IReadOnlyDictionary<int, string> ItemVersions,
    IReadOnlyDictionary<int, LensItemInfo> LensItems,
    IReadOnlyList<LensCompany> LensCompanies);
