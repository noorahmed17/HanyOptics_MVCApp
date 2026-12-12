using System.Data;
using HanyOptics.BusinessLogic.Interfaces;
using HanyOptics.BusinessLogic.Models;
using HanyOptics.DataAccess.Persistence;
using HanyOptics.Domain.Entities;
using HanyOptics.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HanyOptics.BusinessLogic.Services;
public class OrderService : IOrderService
{
    // Shared with NewOrderService - see StoredProcedureErrors for why this isn't a
    // per-service copy.
    private const string DuplicateDataMessage = "بيانات مكررة";

    private readonly HanyOpticsDbContext _dbContext;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger<OrderService> _logger;

    public OrderService(HanyOpticsDbContext dbContext, ICurrentUser currentUser, ILogger<OrderService> logger)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _logger = logger;
    }

    public Task<Order?> GetByIdAsync(int orderId) =>
        _dbContext.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Prescription)
            .Include(o => o.Payments)
            .Include(o => o.StatusLogs)
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.OrderId == orderId);

    public Task<IReadOnlyDictionary<int, string>> GetItemVersionsAsync(int orderId) =>
        SqlReader.WithConnectionAsync<IReadOnlyDictionary<int, string>>(_dbContext, async connection =>
        {
            var rows = await SqlReader.QueryAsync(
                connection,
                "SELECT item_id, dbo.fn_item_version(item_id) AS version FROM dbo.order_items WHERE order_id = @order_id",
                reader => (ItemId: reader.GetInt32(0), Version: reader.IsDBNull(1) ? null : reader.GetString(1)),
                new SqlParameter("@order_id", orderId));

            return rows
                .Where(r => r.Version is not null)
                .ToDictionary(r => r.ItemId, r => r.Version!);
        });

    public async Task<OperationResult> SavePrescriptionAsync(int orderId, int itemId, string? seenVersion, PrescriptionInput prescription,
        IReadOnlyList<(int ItemId, string Version)>? sameItems = null)
    {
        // No version means the page was drawn without one - treated like an old page, never
        // as permission to write without the check.
        if (string.IsNullOrWhiteSpace(seenVersion))
            return OperationResult.Failure("بيانات الصفحة قديمة. أغلق الطلب وافتحه من جديد ثم حاول مرة أخرى.");

        var others = sameItems ?? [];
        if (others.Any(o => string.IsNullOrWhiteSpace(o.Version) || o.ItemId == itemId)
            || others.Select(o => o.ItemId).Distinct().Count() != others.Count)
            return OperationResult.Failure("بيانات الصفحة قديمة. أغلق الطلب وافتحه من جديد ثم حاول مرة أخرى.");

        var problems = PrescriptionRules.Validate(prescription);
        if (problems.Count > 0)
            return OperationResult.Failure(string.Join(" — ", problems.Values.Distinct()));

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        try
        {
            // Every item is locked first, lowest id first so two people saving the same
            // invoice cannot wait on each other. The lock also refuses a page that is out of
            // date, and an item that is not of this order.
            var toLock = others.Select(o => (o.ItemId, o.Version))
                .Append((itemId, seenVersion))
                .OrderBy(x => x.Item1)
                .ToList();
            foreach (var (lockId, lockVersion) in toLock)
                await PrescriptionProcedures.LockForEditAsync(_dbContext, lockId, orderId, lockVersion);

            // The invoice has ONE prescription: this save writes it to every lens item of the
            // order, so the items posted must be exactly the order's active lens items. A lens
            // item added (or cancelled) after the popup was drawn is not in the list - refuse,
            // rather than leave it with another prescription. The posted items are locked, so
            // they cannot change under us; an item added at this very moment is caught by the
            // next save, which lists it. The items may differ from each other before the
            // save (older orders): making them one is what the save is for.
            var lensIds = await _dbContext.OrderItems.AsNoTracking()
                .Where(i => i.OrderId == orderId && i.Status == OrderItemStatus.Active && i.ItemType != OrderItemType.FrameOnly)
                .Select(i => i.ItemId)
                .ToListAsync();
            var postedIds = others.Select(o => o.ItemId).Append(itemId).ToHashSet();
            if (!postedIds.SetEquals(lensIds))
            {
                await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
                return OperationResult.Failure("بيانات الصفحة قديمة. أغلق الطلب وافتحه من جديد ثم حاول مرة أخرى.");
            }

            foreach (var (saveId, _) in toLock)
                await PrescriptionProcedures.SetAsync(_dbContext, saveId, prescription);

            // The figures say which glasses these are (only far -> distance, only near -> reading;
            // both rows or multifocal is the user's choice). Only items that have NO type yet get
            // it: a type chosen by hand is never changed. A plain UPDATE, not
            // sp_set_item_lens_order: that procedure needs a lens-order status, and an item with
            // none yet would be given one as a side effect. Safe here because the column has no
            // trigger, lens-order lines do not store the type, and the only items touched are
            // ones without a type - which the lens page lists as incomplete and cannot send. The
            // items are already locked above; CK_order_items_lens_use guards the value.
            var suggestedUse = prescription.SuggestedLensUse();
            if (suggestedUse is not null)
            {
                foreach (var (useId, _) in toLock)
                    await _dbContext.Database.ExecuteSqlRawAsync(
                        """
                        UPDATE dbo.order_items SET lens_use = @p_use
                        WHERE item_id = @p_item_id AND lens_use IS NULL
                          AND item_type <> N'frame_only' AND status = N'active'
                        """,
                        new SqlParameter("@p_use", SqlDbType.NVarChar, 10) { Value = suggestedUse },
                        new SqlParameter("@p_item_id", useId));
            }

            await transaction.CommitAsync();
            return OperationResult.Success();
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex,
                "SQL error saving a prescription. OrderId={OrderId} ItemId={ItemId} SqlErrors={SqlErrors}",
                orderId, itemId, StoredProcedureErrors.Describe(ex));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error saving a prescription. OrderId={OrderId} ItemId={ItemId}", orderId, itemId);

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    public Task<Doctor?> GetDoctorByIdAsync(int doctorId) =>
        _dbContext.Doctors.AsNoTracking().FirstOrDefaultAsync(d => d.DoctorId == doctorId);

    public async Task<Dictionary<int, string>> GetFrameBarcodesAsync(IEnumerable<int> frameIds)
    {
        var ids = frameIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<int, string>();

        return await _dbContext.Frames
            .AsNoTracking()
            .Where(f => ids.Contains(f.FrameId))
            .ToDictionaryAsync(f => f.FrameId, f => f.Barcode);
    }

    public async Task<IReadOnlyList<Order>> GetAllAsync(int take = 50) =>
        await _dbContext.Orders
            .Include(o => o.OrderItems)
            .AsNoTracking()
            .OrderByDescending(o => o.OrderDate)
            .Take(take)
            .ToListAsync();

    public async Task<int> CreateOrderAsync(Order order)
    {
        _dbContext.Orders.Add(order);
        await _dbContext.SaveChangesAsync();
        return order.OrderId;
    }

    public async Task<PagedResult<OrderListItem>> GetOrderListAsync(
        OrderStatus? status = null,
        DeliveryType? deliveryType = null,
        int? customerId = null,
        DateTime? fromDate = null,
        string? searchTerm = null,
        int? page = null,
        int? pageSize = null)
    {
        // No Include here. The list needs each order's item types and a count, not the item
        // rows themselves - Include would drag every column of every item across for every
        // order on the page. The projection below asks the database for just those two
        // things instead.
        var query = _dbContext.Orders.AsNoTracking().AsQueryable();

        if (status.HasValue)
            query = query.Where(o => o.Status == status.Value);
        if (deliveryType.HasValue)
            query = query.Where(o => o.DeliveryType == deliveryType.Value);
        if (customerId.HasValue)
            query = query.Where(o => o.CustomerId == customerId.Value);
        if (fromDate.HasValue)
            query = query.Where(o => o.OrderDate >= fromDate.Value);

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var pattern = $"%{searchTerm.Trim()}%";

            // Phone lives on customers, not orders, so a phone search needs its own
            // lookup rather than a LIKE directly on the orders query.
            var matchingCustomerIds = await _dbContext.Customers
                .AsNoTracking()
                .Where(c => c.Phone != null && EF.Functions.Like(c.Phone, pattern))
                .Select(c => c.CustomerId)
                .ToListAsync();

            query = query.Where(o =>
                EF.Functions.Like(o.InvoiceNumber, pattern) ||
                (o.CustomerName != null && EF.Functions.Like(o.CustomerName, pattern)) ||
                matchingCustomerIds.Contains(o.CustomerId));
        }

        var total = await query.CountAsync();
        var (currentPage, size) = PagedResult<OrderListItem>.Normalise(page, pageSize ?? PageSizes.Orders, total);

        // Newest DAY first, then the highest invoice number within that day.
        //
        // Ordering by the full timestamp instead would leave the invoice tiebreaker with
        // nothing to do - every order is rung up at a different second, so the numbers would
        // come out scrambled down the column even though the sort was "correct". Truncating
        // to the date is what makes the second key actually sort anything.
        //
        // invoice_number carries a unique index, so it settles every tie on its own and
        // paging stays deterministic. It sorts as text, not as a number: right for the
        // shop's codes (150-999-25, TESTSEED-20260907-020), which are not numeric, though it
        // means a bare "9" would sort after "25".
        //
        // The phone is a join rather than a second round trip, and the item types come back
        // as a small projected list - so one query returns exactly what the page renders.
        var items = await query
            .OrderByDescending(o => o.OrderDate.Date)
            .ThenByDescending(o => o.InvoiceNumber)
            .Skip((currentPage - 1) * size)
            .Take(size)
            .Select(o => new OrderListItem
            {
                OrderId = o.OrderId,
                InvoiceNumber = o.InvoiceNumber,
                OrderDate = o.OrderDate,
                CustomerName = o.CustomerName,
                CustomerPhone = _dbContext.Customers
                    .Where(c => c.CustomerId == o.CustomerId)
                    .Select(c => c.Phone)
                    .FirstOrDefault(),
                ItemTypes = o.OrderItems.Select(i => i.ItemType).Distinct().ToList(),
                ItemCount = o.OrderItems.Count,
                DeliveryType = o.DeliveryType,
                Status = o.Status,
                TotalAmount = o.TotalAmount,
                PaidAmount = o.PaidAmount,
                RemainingAmount = o.RemainingAmount
            })
            .ToListAsync();

        return new PagedResult<OrderListItem>
        {
            Items = items,
            TotalCount = total,
            Page = currentPage,
            PageSize = size
        };
    }

    // ── Staging: validate + describe an edit for the popup's pending list ─────────
    // Nothing here writes to the database - see CommitPendingEditsAsync for the one
    // place that actually does.

    public async Task<StagedEditOutcome> BuildStatusChangeEditAsync(int orderId, OrderStatus newStatus, string? notes)
    {
        var orderExists = await _dbContext.Orders.AsNoTracking().AnyAsync(o => o.OrderId == orderId);
        if (!orderExists)
            return StagedEditOutcome.Failure("الطلب غير موجود");

        // Every status is offered regardless of the order's current one -
        // sp_update_order_status is the sole authority on which transitions are actually
        // valid, and rejects anything else with a clear Arabic RAISERROR message at
        // commit time (see CommitPendingEditsAsync / StoredProcedureErrors.ToUserMessage).
        var summary = $"تحديث الحالة إلى: {StatusLabel(newStatus)}";
        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" — {notes}";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.StatusChange,
            NewStatus = newStatus,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildInvoiceNumberEditAsync(int orderId, string newInvoiceNumber, string? notes)
    {
        var order = await _dbContext.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId);
        if (order is null)
            return StagedEditOutcome.Failure("الطلب غير موجود");

        var trimmed = newInvoiceNumber.Trim();
        if (trimmed.Length == 0)
            return StagedEditOutcome.Failure("رقم الفاتورة مطلوب");

        if (trimmed == order.InvoiceNumber)
            return StagedEditOutcome.Failure("رقم الفاتورة الجديد مطابق للرقم الحالي");

        // Quick feedback while staging; orders.invoice_number's own unique constraint is
        // still the real guard at commit time (ExecUpdateInvoiceNumberAsync), which
        // matters because another order could take this exact number in the time between
        // staging this edit and pressing تأكيد.
        var taken = await _dbContext.Orders.AsNoTracking().AnyAsync(o => o.OrderId != orderId && o.InvoiceNumber == trimmed);
        if (taken)
            return StagedEditOutcome.Failure("رقم الفاتورة مستخدم من قبل — اختر رقمًا آخر");

        // Isolated the same way OrdersController.Isolate() wraps invoice numbers in its own
        // messages: an invoice number mixes digits and letters, both weak/neutral under the
        // bidi algorithm, so embedded in this Arabic sentence it can reorder on screen
        // without these controls. Summary is plain text (HTML-encoded when Razor renders
        // it), so - like those messages - the isolation has to be characters, not a <bdi>
        // tag.
        var summary = $"تغيير رقم الفاتورة: {IsolateBidi(order.InvoiceNumber)} ← {IsolateBidi(trimmed)}";
        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.InvoiceNumberChange,
            NewInvoiceNumber = trimmed,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildFrameSwapEditAsync(int itemId, int? newFrameId, decimal newFrameAgreedPrice, bool returnOldFrameToStock, string? externalFrameNotes, string? notes)
    {
        var item = await _dbContext.OrderItems.AsNoTracking().FirstOrDefaultAsync(i => i.ItemId == itemId);
        if (item is null)
            return StagedEditOutcome.Failure("العنصر غير موجود");

        if (item.Status != OrderItemStatus.Active)
            return StagedEditOutcome.Failure("هذا البند ملغي");

        var usesExternalFrame = newFrameId is null;
        string replacementLabel;

        if (usesExternalFrame)
        {
            // Dropping the inventory frame turns the item into استبدال عدسات, which only
            // makes sense while it still has lenses to fit. A إطار فقط item with no frame
            // has nothing left in it - that is a cancellation, not a frame change.
            if (item.ItemType == OrderItemType.FrameOnly)
                return StagedEditOutcome.Failure("بند «إطار فقط» لا يمكن تحويله لإطار العميل — ألغِ البند بدلًا من ذلك");

            replacementLabel = string.IsNullOrWhiteSpace(externalFrameNotes)
                ? "إطار العميل"
                : $"إطار العميل ({externalFrameNotes})";
        }
        else
        {
            var frame = await _dbContext.Frames.AsNoTracking().FirstOrDefaultAsync(f => f.FrameId == newFrameId);
            if (frame is null)
                return StagedEditOutcome.Failure("الإطار غير موجود");

            replacementLabel = FrameLabel(frame);
        }

        // The two dispositions have very different consequences for stock, so the summary
        // says which one is staged rather than leaving it to be found after تأكيد.
        var oldFrameNote = item.FrameId.HasValue
            ? (returnOldFrameToStock ? " (الإطار القديم يعود للمخزون)" : " (الإطار القديم يُشطب)")
            : string.Empty;

        var summary = $"تغيير الإطار إلى {replacementLabel} — {Pounds(newFrameAgreedPrice)} ج{oldFrameNote}";

        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.FrameSwap,
            ItemId = itemId,
            NewFrameId = newFrameId,
            NewFrameAgreedPrice = newFrameAgreedPrice,
            ReturnOldFrameToStock = returnOldFrameToStock,
            UsesExternalFrame = usesExternalFrame,
            ExternalFrameNotes = externalFrameNotes,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildFrameCompensationEditAsync(int itemId, int newFrameId, decimal newFrameAgreedPrice, string? notes)
    {
        var itemExists = await _dbContext.OrderItems.AsNoTracking().AnyAsync(i => i.ItemId == itemId);
        if (!itemExists)
            return StagedEditOutcome.Failure("العنصر غير موجود");

        var frame = await _dbContext.Frames.AsNoTracking().FirstOrDefaultAsync(f => f.FrameId == newFrameId);
        if (frame is null)
            return StagedEditOutcome.Failure("الإطار غير موجود");

        var summary = $"تعيين إطار تعويضي: {FrameLabel(frame)} — {Pounds(newFrameAgreedPrice)} ج";
        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.FrameCompensation,
            ItemId = itemId,
            NewFrameId = newFrameId,
            NewFrameAgreedPrice = newFrameAgreedPrice,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildPaymentEditAsync(int orderId, decimal amount, PaymentMethod method, string? notes, decimal alreadyStaged = 0)
    {
        var order = await _dbContext.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId);
        if (order is null)
            return StagedEditOutcome.Failure("الطلب غير موجود");

        if (amount <= 0)
            return StagedEditOutcome.Failure("المبلغ غير صحيح");

        // sp_add_payment only allows refunds against a cancelled order, and this path never
        // creates one - caught here so it's said plainly rather than at commit time.
        if (order.Status == OrderStatus.Cancelled)
            return StagedEditOutcome.Failure("الطلب ملغي — لا يمكن تسجيل دفعة عليه");

        if (order.RemainingAmount <= 0)
            return StagedEditOutcome.Failure("الطلب مدفوع بالكامل — لا يوجد مبلغ متبقٍ");

        // What is still owed once the payments already waiting for تأكيد go through - the
        // number this payment is checked against and the one its summary line shows.
        var owed = order.RemainingAmount - alreadyStaged;
        if (owed <= 0)
            return StagedEditOutcome.Failure("الدفعات المضافة للتغييرات المعلقة تغطي المتبقي بالكامل");

        // sp_add_payment permits overpayment (it leaves correcting it to a refund), but at
        // this screen a number bigger than what's owed is almost always a typo, and the
        // app has no notion of customer credit to put the excess into.
        if (amount > owed)
            return StagedEditOutcome.Failure($"المبلغ أكبر من المتبقي ({Pounds(owed)} ج)");

        // Derived, not chosen - same rule as the wizard's opening payment. 'full' only fits
        // a payment that covers the whole order on its own; anything settling the rest of a
        // part-paid order is 'final', and anything short of that is another deposit.
        // (Only the label on the summary line: ExecAddPaymentAsync derives it again at تأكيد.)
        var paymentType = amount == owed
            ? (order.PaidAmount == 0 && alreadyStaged == 0 ? PaymentType.Full : PaymentType.Final)
            : PaymentType.Deposit;

        var remainingAfter = owed - amount;
        var summary = $"تسجيل دفعة: {Pounds(amount)} ج ({PaymentTypeLabel(paymentType)}، {(method == PaymentMethod.Visa ? "فيزا" : "نقدي")})"
            + (remainingAfter > 0 ? $" — المتبقي بعدها {Pounds(remainingAfter)} ج" : " — يكتمل السداد");

        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.Payment,
            PaymentAmount = amount,
            PaymentMethod = method,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildRefundEditAsync(int orderId, decimal amount, PaymentMethod method, string? notes, decimal alreadyStaged = 0)
    {
        var order = await _dbContext.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId);
        if (order is null)
            return StagedEditOutcome.Failure("الطلب غير موجود");

        if (amount <= 0)
            return StagedEditOutcome.Failure("المبلغ غير صحيح");

        if (order.PaidAmount <= 0)
            return StagedEditOutcome.Failure("لا يوجد مبلغ مدفوع لاسترداده");

        // What can still be handed back once the refunds already waiting for تأكيد go through.
        var refundable = order.PaidAmount - alreadyStaged;
        if (refundable <= 0)
            return StagedEditOutcome.Failure("الاستردادات المضافة للتغييرات المعلقة تغطي المدفوع بالكامل");

        // Mirrors sp_add_payment's own guard - you can never hand back more than was
        // actually taken. Caught here so the figure is shown before تأكيد rather than after.
        if (amount > refundable)
            return StagedEditOutcome.Failure($"قيمة الاسترداد أكبر من المدفوع ({Pounds(refundable)} ج)");

        var remainingPaid = refundable - amount;
        var summary = $"استرداد: {Pounds(amount)} ج ({(method == PaymentMethod.Visa ? "فيزا" : "نقدي")})"
            + (remainingPaid > 0 ? $" — يتبقى مدفوع {Pounds(remainingPaid)} ج" : " — يُرد كامل المدفوع");

        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.Refund,
            PaymentAmount = amount,
            PaymentMethod = method,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildLensChangeEditAsync(int itemId, string? lensDescription, bool lensPerEye, string? lensDescriptionLeft, decimal? lensSellPrice, string? notes)
    {
        var item = await _dbContext.OrderItems.AsNoTracking().FirstOrDefaultAsync(i => i.ItemId == itemId);
        if (item is null)
            return StagedEditOutcome.Failure("العنصر غير موجود");

        if (item.Status != OrderItemStatus.Active)
            return StagedEditOutcome.Failure("هذا البند ملغي");

        // إطار فقط has no lens line to replace. Changing that would be changing what kind of
        // item it is, which is a different operation from swapping lenses.
        if (item.ItemType == OrderItemType.FrameOnly)
            return StagedEditOutcome.Failure("بند «إطار فقط» لا يحتوي على عدسات");

        if (string.IsNullOrWhiteSpace(lensDescription))
            return StagedEditOutcome.Failure("أدخل نوع العدسات");

        if (lensDescription.Trim().Length > 200)
            return StagedEditOutcome.Failure("وصف العدسات أطول من 200 حرف");

        // The left eye's own type, only when it really differs from the right one's.
        string? left = null;
        if (lensPerEye)
        {
            var typed = lensDescriptionLeft?.Trim();
            if (string.IsNullOrEmpty(typed))
                return StagedEditOutcome.Failure("اكتب نوع عدسة العين اليسرى");
            if (typed.Length > 200)
                return StagedEditOutcome.Failure("نوع عدسة العين اليسرى أطول من 200 حرف");
            if (!string.Equals(typed, lensDescription.Trim(), StringComparison.OrdinalIgnoreCase))
                left = typed;
        }

        // Two types on one item are ordered from one company: refuse a pair whose list companies differ.
        if (left is not null)
        {
            var differentCompanies = await LensTypeRules.DifferentCompaniesErrorAsync(_dbContext, lensDescription.Trim(), left);
            if (differentCompanies is not null)
                return StagedEditOutcome.Failure(differentCompanies);
        }

        if (lensSellPrice is null)
            return StagedEditOutcome.Failure("أدخل سعر العدسات الجديد");

        if (lensSellPrice < 0)
            return StagedEditOutcome.Failure("سعر العدسات غير صحيح");

        var order = await _dbContext.Orders.AsNoTracking().FirstAsync(o => o.OrderId == item.OrderId);
        if (order.Status is OrderStatus.Delivered or OrderStatus.Cancelled)
            return StagedEditOutcome.Failure("لا يمكن تعديل بند في طلب تم تسليمه أو إلغاؤه");

        var summary = $"تغيير العدسات إلى: {LensDescriptions.Format(lensDescription.Trim(), left)} "
            + $"(كانت: {LensDescriptions.Format(item.LensDescription, item.LensDescriptionLeft)})";

        // Only mentioned when it actually moved - listing an unchanged price as a change
        // makes the pending list harder to read, not more complete.
        if (lensSellPrice.Value != item.LensSellPrice)
            summary += $" — السعر: {Pounds(lensSellPrice.Value)} ج (كان: {Pounds(item.LensSellPrice)} ج)";

        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.LensChange,
            ItemId = itemId,
            LensDescription = lensDescription.Trim(),
            LensDescriptionLeft = left,
            LensSellPrice = lensSellPrice.Value,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildPriceChangeEditAsync(int itemId, decimal? frameAgreedPrice, string? notes)
    {
        var item = await _dbContext.OrderItems.AsNoTracking().FirstOrDefaultAsync(i => i.ItemId == itemId);
        if (item is null)
            return StagedEditOutcome.Failure("العنصر غير موجود");

        if (item.Status != OrderItemStatus.Active)
            return StagedEditOutcome.Failure("هذا البند ملغي");

        // Matches what the popup offers: استبدال عدسات is priced when the lenses are
        // chosen and draws no frame from stock, so it is not repriced here. Enforced rather
        // than left to the UI, so a request that skips the screen cannot do it either.
        if (item.ItemType == OrderItemType.LensesReplace)
            return StagedEditOutcome.Failure("بند «استبدال عدسات» لا يتم تعديل أسعاره من هنا");

        if (frameAgreedPrice is null)
            return StagedEditOutcome.Failure("أدخل سعر الإطار");

        if (frameAgreedPrice < 0)
            return StagedEditOutcome.Failure("السعر غير صحيح");

        var order = await _dbContext.Orders.AsNoTracking().FirstAsync(o => o.OrderId == item.OrderId);
        if (order.Status is OrderStatus.Delivered or OrderStatus.Cancelled)
            return StagedEditOutcome.Failure("لا يمكن تعديل بند في طلب تم تسليمه أو إلغاؤه");

        // Spell out the old and the new figure: this edit changes money without changing
        // anything visible about the item, so the summary is the only place the difference
        // can be seen before تأكيد commits it. The lens half is shown too, unchanged, so
        // the new item total is not a number that appears from nowhere.
        var newTotal = frameAgreedPrice.Value + item.LensSellPrice;
        var summary = $"تعديل سعر الإطار: {Pounds(item.FrameAgreedPrice)} ← {Pounds(frameAgreedPrice.Value)} ج"
                    + $" — إجمالي البند {Pounds(item.ItemTotal)} ← {Pounds(newTotal)} ج";

        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.PriceChange,
            ItemId = itemId,
            NewFrameAgreedPriceOnly = frameAgreedPrice,
            Notes = notes,
            Summary = summary
        });
    }

    public async Task<StagedEditOutcome> BuildItemCancellationEditAsync(int itemId, CancelledFrameDisposition disposition, string? notes)
    {
        var item = await _dbContext.OrderItems.AsNoTracking().FirstOrDefaultAsync(i => i.ItemId == itemId);
        if (item is null)
            return StagedEditOutcome.Failure("العنصر غير موجود");

        if (item.Status != OrderItemStatus.Active)
            return StagedEditOutcome.Failure("هذا البند ملغي بالفعل");

        // sp_cancel_order_item refuses outright once the order is ready or beyond - taking
        // an item off an order that is already assembled and waiting at the counter is
        // treated as an admin decision, not a routine edit. Checked here as well as there,
        // so it is refused while staging rather than after تأكيد, by which point the user
        // has done the work twice.
        var orderStatus = await _dbContext.Orders.AsNoTracking()
            .Where(o => o.OrderId == item.OrderId).Select(o => o.Status).FirstAsync();

        if (orderStatus is OrderStatus.Delivered or OrderStatus.Cancelled)
            return StagedEditOutcome.Failure("لا يمكن إلغاء بند في طلب تم تسليمه أو إلغاؤه");

        if (orderStatus == OrderStatus.Ready)
            return StagedEditOutcome.Failure(
                "الطلب جاهز للاستلام — إلغاء بند في هذه الحالة قرار إداري ويجب إجراؤه يدويًا");

        // Worth saying up front rather than letting it come as a surprise after تأكيد:
        // sp_cancel_order_item cancels the whole order once nothing active is left in it.
        var otherActiveItems = await _dbContext.OrderItems
            .AsNoTracking()
            .CountAsync(i => i.OrderId == item.OrderId && i.ItemId != itemId && i.Status == OrderItemStatus.Active);

        var summary = $"إلغاء البند: {ItemTypeLabel(item.ItemType)} — {Pounds(item.ItemTotal)} ج"
            + (disposition == CancelledFrameDisposition.Damage ? " (الإطار تالف)" : " (إرجاع الإطار للمخزون)");

        if (otherActiveItems == 0)
            summary += " — تنبيه: هذا آخر بند نشط، وسيُلغى الطلب بالكامل";

        if (!string.IsNullOrWhiteSpace(notes))
            summary += $" ({notes})";

        return StagedEditOutcome.Ok(new PendingOrderEdit
        {
            Kind = PendingEditKind.ItemCancellation,
            ItemId = itemId,
            FrameDisposition = disposition,
            Notes = notes,
            Summary = summary
        });
    }

    // Independent per-order attempts, not one shared transaction - a batch that mixes
    // orders in different current statuses is expected to partially fail (e.g. a
    // "cancelled" order can never move to "ready"), and failing the whole batch over
    // one order that was never going to succeed would be worse than reporting exactly
    // which ones didn't make it.
    public async Task<BulkStatusUpdateResult> BulkUpdateStatusAsync(IReadOnlyList<int> orderIds, OrderStatus newStatus, string? notes)
    {
        var invoiceNumbers = await _dbContext.Orders
            .AsNoTracking()
            .Where(o => orderIds.Contains(o.OrderId))
            .ToDictionaryAsync(o => o.OrderId, o => o.InvoiceNumber);

        var failures = new List<BulkStatusUpdateFailure>();
        var successCount = 0;

        foreach (var orderId in orderIds)
        {
            try
            {
                await ExecUpdateStatusAsync(orderId, newStatus, notes);
                successCount++;
            }
            catch (SqlException ex)
            {
                _logger.LogError(ex,
                    "SQL error in bulk status update. OrderId={OrderId} NewStatus={NewStatus} SqlErrors={SqlErrors}",
                    orderId, newStatus, StoredProcedureErrors.Describe(ex));

                failures.Add(new BulkStatusUpdateFailure(
                    orderId,
                    invoiceNumbers.GetValueOrDefault(orderId, orderId.ToString()),
                    StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage)));
            }
        }

        return new BulkStatusUpdateResult { SuccessCount = successCount, Failures = failures };
    }

    // ── Commit: the only place any of this actually reaches the database ──────────
    // Every staged edit is applied inside one transaction, so the popup's "several
    // operations, one تأكيد" promise is a real all-or-nothing guarantee: if the third
    // edit fails (a frame someone else took in the meantime, say), the first two are
    // rolled back too rather than left half-applied.
    public async Task<OperationResult> CommitPendingEditsAsync(int orderId, IReadOnlyList<PendingOrderEdit> edits)
    {
        if (edits.Count == 0)
            return OperationResult.Success();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        try
        {
            foreach (var edit in edits)
            {
                switch (edit.Kind)
                {
                    case PendingEditKind.StatusChange:
                        await ExecUpdateStatusAsync(orderId, edit.NewStatus!.Value, edit.Notes);
                        break;
                    case PendingEditKind.FrameSwap:
                        await ExecSwapFrameAsync(edit.ItemId!.Value, edit.NewFrameId, edit.NewFrameAgreedPrice!.Value, edit.ReturnOldFrameToStock ?? false, edit.UsesExternalFrame, edit.ExternalFrameNotes, edit.Notes);
                        break;
                    case PendingEditKind.FrameCompensation:
                        await ExecAssignCompensationAsync(edit.ItemId!.Value, edit.NewFrameId!.Value, edit.NewFrameAgreedPrice!.Value, edit.Notes);
                        break;
                    case PendingEditKind.ItemCancellation:
                        await ExecCancelItemAsync(edit.ItemId!.Value, edit.FrameDisposition!.Value, edit.Notes);
                        break;
                    case PendingEditKind.Payment:
                        await ExecAddPaymentAsync(orderId, edit.PaymentAmount!.Value, edit.PaymentMethod!.Value, edit.Notes);
                        break;
                    case PendingEditKind.Refund:
                        await ExecAddRefundAsync(orderId, edit.PaymentAmount!.Value, edit.PaymentMethod!.Value, edit.Notes);
                        break;
                    case PendingEditKind.LensChange:
                        await ExecUpdateLensesAsync(edit.ItemId!.Value, edit.LensDescription, edit.LensDescriptionLeft, edit.LensSellPrice);
                        break;
                    case PendingEditKind.PriceChange:
                        await ExecUpdateItemPricesAsync(edit.ItemId!.Value, edit.NewFrameAgreedPriceOnly);
                        break;
                    case PendingEditKind.InvoiceNumberChange:
                        await ExecUpdateInvoiceNumberAsync(orderId, edit.NewInvoiceNumber!);
                        break;
                }
            }

            await transaction.CommitAsync();
            return OperationResult.Success();
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex,
                "SQL error committing pending edits. OrderId={OrderId} Edits={Edits} SqlErrors={SqlErrors}",
                orderId, DescribeEdits(edits), StoredProcedureErrors.Describe(ex));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Unexpected error committing pending edits. OrderId={OrderId} Edits={Edits}",
                orderId, DescribeEdits(edits));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    private Task ExecUpdateStatusAsync(int orderId, OrderStatus newStatus, string? notes) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            "EXEC sp_update_order_status @order_id=@p_order_id, @new_status=@p_new_status, @changed_by=@p_changed_by, @notes=@p_notes",
            new SqlParameter("@p_order_id", orderId),
            new SqlParameter("@p_new_status", StatusToDb(newStatus)),
            new SqlParameter("@p_changed_by", _currentUser.RequireUserId()),
            new SqlParameter("@p_notes", SqlDbType.NVarChar, 500) { Value = (object?)notes ?? DBNull.Value });

    // 'available' hands the old frame back to stock as sellable; 'damaged' writes it off to
    // frame_damage_log. Either way sp_swap_frame repoints the item and the T2 trigger
    // re-sums the order total off the new agreed price.
    //
    // A null @new_frame_id is how the SP is told the item no longer draws a frame from
    // inventory - the customer brought their own - so it also gets @new_item_type
    // 'lenses_replace' and the description of what they brought. Sending the item type only
    // in that direction matters: an item keeping an inventory frame must keep its own type.
    private Task ExecSwapFrameAsync(int itemId, int? newFrameId, decimal newFrameAgreedPrice, bool returnOldFrameToStock, bool usesExternalFrame, string? externalFrameNotes, string? notes) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_swap_frame
                @item_id = @p_item_id, @new_frame_agreed_price = @p_new_frame_agreed_price,
                @new_frame_id = @p_new_frame_id, @old_frame_disposition = @p_old_frame_disposition,
                @new_item_type = @p_new_item_type, @external_frame_notes = @p_external_frame_notes,
                @discount_reason = @p_discount_reason, @changed_by = @p_changed_by
            """,
            new SqlParameter("@p_item_id", itemId),
            new SqlParameter("@p_new_frame_agreed_price", newFrameAgreedPrice),
            new SqlParameter("@p_new_frame_id", SqlDbType.Int) { Value = (object?)newFrameId ?? DBNull.Value },
            new SqlParameter("@p_old_frame_disposition", returnOldFrameToStock ? "available" : "damaged"),
            new SqlParameter("@p_new_item_type", SqlDbType.NVarChar, 20) { Value = usesExternalFrame ? "lenses_replace" : DBNull.Value },
            new SqlParameter("@p_external_frame_notes", SqlDbType.NVarChar, 200) { Value = usesExternalFrame ? (object?)externalFrameNotes ?? DBNull.Value : DBNull.Value },
            new SqlParameter("@p_discount_reason", SqlDbType.NVarChar, 200) { Value = (object?)notes ?? DBNull.Value },
            new SqlParameter("@p_changed_by", _currentUser.RequireUserId()));

    private Task ExecAssignCompensationAsync(int itemId, int newFrameId, decimal newFrameAgreedPrice, string? notes) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_assign_compensation_frame
                @item_id = @p_item_id, @frame_id = @p_frame_id,
                @price_option = @p_price_option, @custom_price = @p_custom_price,
                @notes = @p_notes, @changed_by = @p_changed_by
            """,
            new SqlParameter("@p_item_id", itemId),
            new SqlParameter("@p_frame_id", newFrameId),
            new SqlParameter("@p_price_option", "custom"),
            new SqlParameter("@p_custom_price", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = newFrameAgreedPrice },
            new SqlParameter("@p_notes", SqlDbType.NVarChar, 200) { Value = (object?)notes ?? DBNull.Value },
            new SqlParameter("@p_changed_by", _currentUser.RequireUserId()));

    // payment_type is worked out here rather than carried on the staged edit: another edit
    // in the same batch (a frame swap, a cancelled item) can move the order total before
    // this runs, so the figure the popup showed when the payment was staged may no longer
    // hold. Reading the order inside the transaction means the type always matches what is
    // actually owed at the moment the payment lands.
    private async Task ExecAddPaymentAsync(int orderId, decimal amount, PaymentMethod method, string? notes)
    {
        var order = await _dbContext.Orders.AsNoTracking().FirstAsync(o => o.OrderId == orderId);

        var paymentType = amount >= order.RemainingAmount
            ? (order.PaidAmount == 0 ? PaymentType.Full : PaymentType.Final)
            : PaymentType.Deposit;

        await _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_add_payment
                @order_id = @p_order_id, @amount = @p_amount,
                @payment_type = @p_payment_type, @payment_method = @p_payment_method,
                @received_by = @p_received_by, @notes = @p_notes
            """,
            new SqlParameter("@p_order_id", orderId),
            new SqlParameter("@p_amount", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = amount },
            new SqlParameter("@p_payment_type", PaymentTypeToDb(paymentType)),
            new SqlParameter("@p_payment_method", method == PaymentMethod.Visa ? "visa" : "cash"),
            new SqlParameter("@p_received_by", _currentUser.RequireUserId()),
            new SqlParameter("@p_notes", SqlDbType.NVarChar, 500) { Value = (object?)notes ?? DBNull.Value });
    }

    // One of three writes in the app with no stored procedure behind it (the others are
    // ExecUpdateItemPricesAsync and ExecUpdateInvoiceNumberAsync), so this statement
    // carries the responsibility an SP normally would.
    //
    // The guards live in the WHERE clause rather than in C# alone: the checks in
    // BuildLensChangeEditAsync happen when the edit is staged, which can be minutes before
    // تأكيد commits it, and an order delivered by someone else in between must not be
    // quietly edited. When those guards match nothing, the statement raises rather than
    // reporting success for a write that did not happen - which also routes the message
    // through the same path as every SP rejection, so it reaches the user in Arabic.
    //
    // Description (both eyes' types: the left one is cleared when the change has only one) and
    // price together - they are one change. Nothing recomputes item_total
    // or the order total here; the computed column and trigger T2 do that, exactly as they
    // do for the stored procedures.
    private Task ExecUpdateLensesAsync(int itemId, string? lensDescription, string? lensDescriptionLeft, decimal? lensSellPrice) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            """
            UPDATE oi
            SET oi.lens_description = @p_lens_description,
                oi.lens_description_left = @p_lens_description_left,
                oi.lens_sell_price  = COALESCE(@p_lens_price, oi.lens_sell_price)
            FROM order_items oi
            INNER JOIN orders o ON o.order_id = oi.order_id
            WHERE oi.item_id = @p_item_id
              AND oi.status  = 'active'
              AND o.status NOT IN ('delivered', 'cancelled');

            IF @@ROWCOUNT = 0
                THROW 50000, N'تعذر تغيير العدسات — البند ملغي أو الطلب تم تسليمه أو إلغاؤه', 1;
            """,
            new SqlParameter("@p_item_id", itemId),
            new SqlParameter("@p_lens_description", SqlDbType.NVarChar, 200) { Value = (object?)lensDescription ?? DBNull.Value },
            new SqlParameter("@p_lens_description_left", SqlDbType.NVarChar, 200) { Value = (object?)lensDescriptionLeft ?? DBNull.Value },
            new SqlParameter("@p_lens_price", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = (object?)lensSellPrice ?? DBNull.Value });

    // Like ExecUpdateLensesAsync, this has no stored procedure behind it, so the statement
    // carries the guards itself rather than trusting the checks made when the edit was
    // staged - which can be minutes earlier, and an order delivered by someone else in the
    // meantime must not be quietly repriced.
    //
    // The frame price only. The lens side moves with the lenses in ExecUpdateLensesAsync,
    // so there is exactly one route to each number.
    //
    // Nothing recomputes item_total or the order total here - the computed column and
    // trigger T2 do that, exactly as they do for the stored procedures.
    private Task ExecUpdateItemPricesAsync(int itemId, decimal? frameAgreedPrice) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            """
            UPDATE oi
            SET oi.frame_agreed_price = COALESCE(@p_frame_price, oi.frame_agreed_price)
            FROM order_items oi
            INNER JOIN orders o ON o.order_id = oi.order_id
            WHERE oi.item_id = @p_item_id
              AND oi.status  = 'active'
              AND o.status NOT IN ('delivered', 'cancelled');

            IF @@ROWCOUNT = 0
                THROW 50000, N'تعذر تعديل سعر الإطار — البند ملغي أو الطلب تم تسليمه أو إلغاؤه', 1;
            """,
            new SqlParameter("@p_item_id", itemId),
            new SqlParameter("@p_frame_price", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = (object?)frameAgreedPrice ?? DBNull.Value });

    // The third write with no stored procedure behind it. Unlike the other two, this one
    // carries no order-status guard - correcting a typo in the invoice number is a data
    // correction, not a business-rule-bearing change, so it's allowed regardless of where
    // the order is in its lifecycle. The real guard is the WHERE clause matching no row
    // (an order deleted between staging and تأكيد, which cannot happen today but costs
    // nothing to check) and orders.invoice_number's own unique constraint, which turns a
    // collision into SqlException 2627 - already mapped to the same duplicate-data
    // message every other unique-key violation gets (see StoredProcedureErrors).
    private Task ExecUpdateInvoiceNumberAsync(int orderId, string newInvoiceNumber) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            """
            UPDATE orders
            SET invoice_number = @p_invoice_number
            WHERE order_id = @p_order_id;

            IF @@ROWCOUNT = 0
                THROW 50000, N'تعذر تغيير رقم الفاتورة — الطلب غير موجود', 1;
            """,
            new SqlParameter("@p_order_id", orderId),
            new SqlParameter("@p_invoice_number", SqlDbType.NVarChar, 50) { Value = newInvoiceNumber });

    // A refund is a payment row with payment_type='refund'; trigger T1 subtracts it when it
    // re-sums orders.paid_amount, so remaining_amount follows on its own. No amount is
    // re-derived here the way a payment's type is - a refund is only ever the figure staff
    // entered, and sp_add_payment caps it at what was actually paid.
    private Task ExecAddRefundAsync(int orderId, decimal amount, PaymentMethod method, string? notes) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_add_payment
                @order_id = @p_order_id, @amount = @p_amount,
                @payment_type = @p_payment_type, @payment_method = @p_payment_method,
                @received_by = @p_received_by, @notes = @p_notes
            """,
            new SqlParameter("@p_order_id", orderId),
            new SqlParameter("@p_amount", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = amount },
            new SqlParameter("@p_payment_type", "refund"),
            new SqlParameter("@p_payment_method", method == PaymentMethod.Visa ? "visa" : "cash"),
            new SqlParameter("@p_received_by", _currentUser.RequireUserId()),
            new SqlParameter("@p_notes", SqlDbType.NVarChar, 500) { Value = (object?)notes ?? DBNull.Value });

    // Cancelling the item flips order_items.status to 'cancelled', which the T2 trigger
    // picks up: it re-sums item_total across the order's remaining active items into
    // orders.total_amount, so the cancelled item's money drops out of the order total
    // automatically. Nothing here needs to compute that.
    private Task ExecCancelItemAsync(int itemId, CancelledFrameDisposition disposition, string? notes) =>
        _dbContext.Database.ExecuteSqlRawAsync(
            "EXEC sp_cancel_order_item @item_id=@p_item_id, @frame_disposition=@p_frame_disposition, @changed_by=@p_changed_by, @notes=@p_notes",
            new SqlParameter("@p_item_id", itemId),
            new SqlParameter("@p_frame_disposition", disposition == CancelledFrameDisposition.Damage ? "damage" : "return"),
            new SqlParameter("@p_changed_by", _currentUser.RequireUserId()),
            new SqlParameter("@p_notes", SqlDbType.NVarChar, 500) { Value = (object?)notes ?? DBNull.Value });

    private static string DescribeEdits(IReadOnlyList<PendingOrderEdit> edits) =>
        string.Join(", ", edits.Select(e => $"{e.Kind}(item:{e.ItemId})"));

    // Same two invisible bidi-isolation characters as OrdersController.Isolate() (U+2066
    // LEFT-TO-RIGHT ISOLATE / U+2069 POP DIRECTIONAL ISOLATE) - see
    // BuildInvoiceNumberEditAsync for why an invoice number needs this. Built from code
    // points rather than written as literal characters for the same reason Isolate() is:
    // both are invisible, and unseen bidi controls in source read differently from how
    // they run.
    private static string IsolateBidi(string text) => (char)0x2066 + text + (char)0x2069;


    // Whole pounds as the rest of the app shows them; piasters only when there are any -
    // the same rule as ExpenseDisplay.Money - so a pending edit never shows 800 for 799.50.
    private static string Pounds(decimal value) => value.ToString(value % 1 == 0 ? "N0" : "N2");

    private static string StatusLabel(OrderStatus s) => s switch
    {
        OrderStatus.Sold => "قيد التجهيز",
        OrderStatus.Ready => "جاهز للاستلام",
        OrderStatus.Delivered => "تم التسليم",
        OrderStatus.Cancelled => "ملغي",
        _ => s.ToString()
    };

    private static string PaymentTypeLabel(PaymentType t) => t switch
    {
        PaymentType.Deposit => "عربون",
        PaymentType.Final => "دفعة نهائية",
        PaymentType.Full => "دفع كامل",
        PaymentType.Refund => "استرداد",
        _ => t.ToString()
    };

    private static string PaymentTypeToDb(PaymentType t) => t switch
    {
        PaymentType.Deposit => "deposit",
        PaymentType.Final => "final",
        PaymentType.Full => "full",
        PaymentType.Refund => "refund",
        _ => throw new ArgumentOutOfRangeException(nameof(t))
    };

    private static string ItemTypeLabel(OrderItemType t) => t switch
    {
        OrderItemType.FrameLenses => "إطار+عدسات",
        OrderItemType.FrameOnly => "إطار فقط",
        OrderItemType.LensesReplace => "استبدال عدسات",
        _ => t.ToString()
    };

    private static string FrameLabel(Frame frame) => $"{frame.Brand} {frame.ModelName}".Trim();

    private static string StatusToDb(OrderStatus status) => status switch
    {
        OrderStatus.Sold => "sold",
        OrderStatus.Ready => "ready",
        OrderStatus.Delivered => "delivered",
        OrderStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}
