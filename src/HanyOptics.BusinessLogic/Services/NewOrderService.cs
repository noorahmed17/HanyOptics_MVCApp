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

// Backs the "new order" wizard (customer -> items -> payment) on top of the DB's own
// sp_create_order / sp_add_order_item / sp_add_payment stored procedures. Those SPs own
// all the business-rule validation (frame availability via T3, invoice uniqueness, status
// transitions) and raise clear Arabic errors (RAISERROR) when they reject an operation -
// this service passes those messages straight through instead of re-validating the same
// rules in C#.
//
// While the wizard is running nothing is written: the order lives in an OrderDraft held
// by the caller (see IOrderDraftStore). Everything is inserted in one go by
// CommitDraftAsync when the user finishes the last step.
public class NewOrderService : INewOrderService
{
    // Shared with OrderService - see StoredProcedureErrors for why this isn't a
    // per-service copy. The wizard can name the fields a collision is actually possible
    // on, which the order-edit paths can't, so only this string is per-service.
    private const string DuplicateDataMessage = "البيانات مكررة — تحقق من رقم الفاتورة أو الباركود";

    private readonly HanyOpticsDbContext _dbContext;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger<NewOrderService> _logger;

    public NewOrderService(HanyOpticsDbContext dbContext, ICurrentUser currentUser, ILogger<NewOrderService> logger)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _logger = logger;
    }

    public async Task<CustomerLookupResult> LookupCustomerByPhoneAsync(string phone)
    {
        // Looked up in the stored spelling, so "0101 234 5678" finds 01012345678.
        var normalized = EgyptianMobile.Normalize(phone);
        if (normalized is null)
            return new CustomerLookupResult { Found = false, Valid = false };

        // The walk-in number is not a registered customer: never hand back «زبون عابر» as
        // a name to auto-fill (step 1 refuses this number in phone mode anyway).
        if (WalkInCustomer.IsWalkInPhone(normalized))
            return new CustomerLookupResult { Found = false, Valid = false };

        var customer = await _dbContext.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Phone == normalized);

        if (customer is null)
            return new CustomerLookupResult { Found = false, Valid = true };

        return new CustomerLookupResult
        {
            Found = true,
            Valid = true,
            CustomerId = customer.CustomerId,
            Name = customer.Name,
            Phone = customer.Phone,
            Notes = customer.Notes
        };
    }

    public Task<Customer?> GetCustomerAsync(int customerId) =>
        _dbContext.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.CustomerId == customerId);

    public async Task<FrameLookupResult> LookupFrameByBarcodeAsync(string barcode)
    {
        var frame = await _dbContext.Frames
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Barcode == barcode);

        if (frame is null)
            return new FrameLookupResult { Found = false, Message = "لا يوجد إطار بهذا الباركود" };

        if (frame.Status != FrameStatus.Available || frame.QtyAvailable <= 0)
            return new FrameLookupResult { Found = false, Message = "الإطار غير متاح حاليًا (محجوز أو غير موجود بالمخزون)" };

        return new FrameLookupResult
        {
            Found = true,
            FrameId = frame.FrameId,
            Barcode = frame.Barcode,
            Brand = frame.Brand,
            ModelName = frame.ModelName,
            Color = frame.Color,
            Size = frame.Size,
            SellPrice = frame.SellPrice,
            CostPrice = frame.CostPrice,
            QtyAvailable = frame.QtyAvailable,
            TrackingType = frame.TrackingType.ToString(),
            Category = frame.Category.ToString()
        };
    }

    public async Task<IReadOnlyList<Doctor>> GetDoctorsAsync() =>
        await _dbContext.Doctors.AsNoTracking().OrderBy(d => d.Name).ToListAsync();

    // The names in dbo.lens_types (kept by SQL), the 30 most used first (items whose type - either
    // eye's - is that name; a type never ordered yet comes after, by name). With a term, the ones
    // containing it, in the same order. CHARINDEX rather than LIKE so a typed % or _ is just a
    // character.
    public Task<IReadOnlyList<string>> GetLensSuggestionsAsync(string? term = null)
    {
        var t = string.IsNullOrWhiteSpace(term) ? null : term.Trim();
        if (t is { Length: > 200 })
            return Task.FromResult<IReadOnlyList<string>>([]);

        return SqlReader.WithConnectionAsync<IReadOnlyList<string>>(_dbContext, async connection =>
            await SqlReader.QueryAsync(
                connection,
                """
                SELECT TOP (30) t.name
                FROM dbo.lens_types t
                OUTER APPLY (SELECT COUNT(*) AS uses
                             FROM dbo.order_items i
                             WHERE i.lens_description = t.name OR i.lens_description_left = t.name) u
                WHERE @term IS NULL OR CHARINDEX(@term, t.name) > 0
                ORDER BY u.uses DESC, t.name;
                """,
                r => r.GetString(0),
                new SqlParameter("@term", SqlDbType.NVarChar, 200) { Value = (object?)t ?? DBNull.Value }));
    }

    public Task<bool> IsInvoiceNumberTakenAsync(string invoiceNumber) =>
        _dbContext.Orders.AsNoTracking().AnyAsync(o => o.InvoiceNumber == invoiceNumber);

    // ── Step 2: turn one filled-in form into a draft item ─────────────────
    // Pure validation - no reservation, no insert. The frame is only looked up so the
    // draft can carry its id and a label to show back to the user; it stays available to
    // everyone else until this order is actually committed.
    public async Task<DraftItemOutcome> ValidateItemAsync(NewOrderItemRequest request)
    {
        var needsFrame = request.ItemType is OrderItemType.FrameLenses or OrderItemType.FrameOnly;
        var needsLens = request.ItemType is OrderItemType.FrameLenses or OrderItemType.LensesReplace;

        // Whether the customer's own frame is relevant at all - it's an optional free-text
        // note, so this only decides whether the value is kept, never whether it's required.
        var usesExternalFrame = request.ItemType == OrderItemType.LensesReplace;

        var barcodeProvided = !string.IsNullOrWhiteSpace(request.FrameBarcode);

        var isBlank = !barcodeProvided
            && string.IsNullOrWhiteSpace(request.ExternalFrameNotes)
            && string.IsNullOrWhiteSpace(request.LensDescription)
            // «كل عين نوع مختلف» with only the left box typed is not a blank form: it must be
            // refused (the right type is missing), not silently dropped.
            && !(needsLens && request.LensPerEye && !string.IsNullOrWhiteSpace(request.LensDescriptionLeft))
            && !request.FrameAgreedPrice.HasValue
            && !request.LensSellPrice.HasValue;

        if (isBlank)
            return DraftItemOutcome.BlankItem();

        Frame? frame = null;
        if (needsFrame && barcodeProvided)
            frame = await _dbContext.Frames.AsNoTracking().FirstOrDefaultAsync(f => f.Barcode == request.FrameBarcode);

        var errors = new Dictionary<string, string>();

        if (needsFrame)
        {
            if (!barcodeProvided)
                errors[nameof(request.FrameBarcode)] = "أدخل باركود الإطار";
            else if (frame is null)
                errors[nameof(request.FrameBarcode)] = "لا يوجد إطار بهذا الباركود";
            else if (frame.Status != FrameStatus.Available || frame.QtyAvailable <= 0)
                errors[nameof(request.FrameBarcode)] = "الإطار غير متاح حاليًا (محجوز أو غير موجود بالمخزون)";

            if (!request.FrameAgreedPrice.HasValue)
                errors[nameof(request.FrameAgreedPrice)] = "أدخل السعر المتفق عليه";
        }

        // For استبدال عدسات the customer brings their own frame, so describing it is a
        // nice-to-have note only - the lens details below are what actually matter.

        if (needsLens)
        {
            if (string.IsNullOrWhiteSpace(request.LensDescription))
                errors[nameof(request.LensDescription)] = "أدخل وصف العدسات";
            else if (request.LensDescription.Trim().Length > 200)
                errors[nameof(request.LensDescription)] = "وصف العدسات أطول من 200 حرف";
            if (!request.LensSellPrice.HasValue)
                errors[nameof(request.LensSellPrice)] = "أدخل سعر بيع العدسات";
        }

        // A frame-only item has no lenses, so no prescription: whatever the form still
        // carries (typed before the type was switched, say) is dropped, not saved.
        var prescription = new PrescriptionInput();
        if (needsLens)
        {
            prescription.CopyFrom(request);
            foreach (var (field, message) in PrescriptionRules.Validate(prescription))
                errors[field] = message;
        }

        // «كل عين نوع مختلف»: the box then holds the RIGHT eye's type and a second one the left's.
        // A left type equal to the right one is no difference, so it is stored as nothing.
        string? lensDescriptionLeft = null;
        if (needsLens && request.LensPerEye)
        {
            var left = request.LensDescriptionLeft?.Trim();
            if (string.IsNullOrEmpty(left))
                errors[nameof(request.LensDescriptionLeft)] = "اكتب نوع عدسة العين اليسرى";
            else if (left.Length > 200)
                errors[nameof(request.LensDescriptionLeft)] = "نوع عدسة العين اليسرى أطول من 200 حرف";
            else if (!string.Equals(left, request.LensDescription?.Trim(), StringComparison.OrdinalIgnoreCase))
                lensDescriptionLeft = left;
        }

        // Two types on one item are ordered from one company: refuse a pair whose list companies differ.
        if (lensDescriptionLeft is not null && !string.IsNullOrWhiteSpace(request.LensDescription)
            && !errors.ContainsKey(nameof(request.LensDescription)))
        {
            var differentCompanies = await LensTypeRules.DifferentCompaniesErrorAsync(
                _dbContext, request.LensDescription.Trim(), lensDescriptionLeft);
            if (differentCompanies is not null)
                errors[nameof(request.LensDescriptionLeft)] = differentCompanies;
        }

        // The lenses' own choice - what the glasses are for, whether they are ordered from a
        // company, and which. Only an item that has lenses carries one.
        string? lensSupplierName = null;
        if (needsLens)
        {
            foreach (var (field, message) in LensOrderRules.Validate(request, !prescription.IsEmpty))
                errors[field] = message;

            if (errors.Count == 0 && request.LensOrderStatus is not null && request.LensOrderStatus != LensOrderStatuses.Stock
                && request.LensSupplierId is { } supplierId)
            {
                lensSupplierName = await GetLensCompanyNameAsync(supplierId);
                if (lensSupplierName is null)
                    errors[nameof(request.LensSupplierId)] = "شركة العدسات غير موجودة — اخترها من القائمة";
            }
        }

        if (errors.Count > 0)
            return DraftItemOutcome.Invalid(errors);

        var item = new OrderDraftItem
        {
            ItemType = request.ItemType,
            FrameId = needsFrame ? frame?.FrameId : null,
            FrameBarcode = needsFrame ? frame?.Barcode : null,
            FrameLabel = needsFrame && frame is not null ? $"{frame.Brand} {frame.ModelName}".Trim() : null,
            FrameAgreedPrice = needsFrame ? request.FrameAgreedPrice ?? 0 : 0,
            ExternalFrameNotes = usesExternalFrame ? request.ExternalFrameNotes : null,
            LensDescription = needsLens ? request.LensDescription?.Trim() : null,
            LensDescriptionLeft = needsLens ? lensDescriptionLeft : null,
            LensSellPrice = needsLens ? request.LensSellPrice ?? 0 : 0,
            // Always zero. The counter does not know the lab's price when the order is
            // taken, so there is nothing truthful to record here - and a guessed figure
            // would be worse than none, since the profit reports would present it as fact.
            // Consequence worth knowing: lens cost is unknown for orders created this way,
            // so their lens profit reads as the full lens revenue.
            LensCostPrice = 0,
            Notes = request.Notes
        };
        item.CopyFrom(prescription);

        // From the shelf there is no company and no eye to order; an item with no lenses has
        // no lens choice at all.
        if (needsLens)
        {
            item.CopyLensOrderFrom(request);
            if (item.LensOrderStatus == LensOrderStatuses.Stock)
            {
                item.LensSupplierId = null;
                item.LensEyes = null;
            }
            else if (item.LensOrderStatus is not null && prescription.WrittenEyes() is var written
                     && (written == LensEyes.Right || written == LensEyes.Left))
            {
                // One side written: the order can only be for that eye. With both sides (or none)
                // the box stands and the program never changes it - one eye from the company and
                // the other from the shelf is an everyday case. The eye is shown in the items list
                // and in the order details, so a wrong one is seen before it is sent.
                item.LensEyes = written;
            }
            item.LensSupplierName = lensSupplierName;
        }

        return DraftItemOutcome.Ok(item);
    }

    private Task<string?> GetLensCompanyNameAsync(int supplierId) =>
        SqlReader.WithConnectionAsync<string?>(_dbContext, async connection =>
        {
            var rows = await SqlReader.QueryAsync(
                connection,
                "SELECT name FROM dbo.suppliers WHERE supplier_id = @id AND supplier_type = N'lenses';",
                r => r.GetString(0),
                new SqlParameter("@id", supplierId));
            return rows.FirstOrDefault();
        });

    // ── Step 3: the single write ──────────────────────────────────────────
    // Creates the customer (if new), the order, every item and the opening payment as one
    // unit. Everything runs inside a transaction so a failure part-way through - a frame
    // someone else reserved in the meantime, a duplicate invoice number - leaves the
    // database exactly as it was, with no half-built order.
    public async Task<CommitDraftOutcome> CommitDraftAsync(OrderDraft draft, NewOrderPaymentRequest payment)
    {
        if (draft.Items.Count == 0)
            return CommitDraftOutcome.Failure("أضف بندًا واحدًا على الأقل قبل تسجيل الطلب");

        var amount = payment.Amount ?? 0;
        if (amount < 0)
            return CommitDraftOutcome.Failure("المبلغ غير صحيح");
        if (amount > draft.TotalAmount)
            return CommitDraftOutcome.Failure("المبلغ المدخل أكبر من إجمالي الطلب");

        var (phone, name) = ResolveCustomerIdentity(draft.IsWalkIn, draft.Phone, draft.CustomerName);

        Customer customer;
        bool isNewCustomer;
        try
        {
            (customer, isNewCustomer) = await ResolveOrCreateCustomerAsync(phone, name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to resolve/create customer while committing order draft. Invoice={Invoice} Phone={Phone} IsWalkIn={IsWalkIn}",
                draft.InvoiceNumber, phone, draft.IsWalkIn);
            return CommitDraftOutcome.Failure(StoredProcedureErrors.GenericMessage);
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        try
        {
            var orderId = await CreateOrderAsync(draft, customer);

            foreach (var item in draft.Items)
                await AddOrderItemAsync(orderId, item);

            if (amount > 0)
                await AddPaymentAsync(orderId, amount, draft.TotalAmount, payment.PaymentMethod);

            // An immediate-delivery order is handed over at the counter the moment it is taken,
            // so it is closed here rather than left waiting for a separate status change nobody
            // will make. Inside the same transaction as everything else: the order is either
            // saved as delivered or not saved at all.
            if (draft.DeliveryType == DeliveryType.Immediate)
                await MarkDeliveredAsync(orderId);
            
            await transaction.CommitAsync();
            return CommitDraftOutcome.Success(orderId);
        }
        catch (SqlException ex)
        {
            // Every SQL Server message in the exception is logged, not just the first -
            // the SP's real RAISERROR reason is frequently not the one ex.Message shows.
            _logger.LogError(ex,
                "SQL error committing order draft. Invoice={Invoice} CustomerId={CustomerId} Items={ItemCount} Total={Total} Paid={Paid} SqlErrors={SqlErrors}",
                draft.InvoiceNumber, customer.CustomerId, draft.Items.Count, draft.TotalAmount, amount,
                StoredProcedureErrors.Describe(ex));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            if (isNewCustomer)
                await TryDeleteOrphanCustomerAsync(customer.CustomerId);
            return CommitDraftOutcome.Failure(StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Unexpected error committing order draft. Invoice={Invoice} CustomerId={CustomerId} Items={ItemCount} Total={Total} Paid={Paid}",
                draft.InvoiceNumber, customer.CustomerId, draft.Items.Count, draft.TotalAmount, amount);

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            if (isNewCustomer)
                await TryDeleteOrphanCustomerAsync(customer.CustomerId);
            return CommitDraftOutcome.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    // The reverse of what ValidateItemAsync produces. FrameBarcode is what the form works
    // in - the id and label are re-resolved from it when the corrected item is validated
    // again - so an item reopened for editing shows the barcode the user originally typed.
    public NewOrderItemRequest ToRequest(OrderDraftItem item)
    {
        var request = new NewOrderItemRequest
        {
            ItemType = item.ItemType,
            FrameBarcode = item.FrameBarcode,
            FrameAgreedPrice = item.FrameAgreedPrice,
            ExternalFrameNotes = item.ExternalFrameNotes,
            LensDescription = item.LensDescription,
            LensPerEye = item.LensDescriptionLeft is not null,
            LensDescriptionLeft = item.LensDescriptionLeft,
            LensSellPrice = item.LensSellPrice,
            Notes = item.Notes
        };
        request.CopyFrom(item);
        request.CopyLensOrderFrom(item);
        return request;
    }

    public async Task<AddItemToOrderOutcome> AddItemToExistingOrderAsync(int orderId, NewOrderItemRequest request)
    {
        var order = await _dbContext.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId);
        if (order is null)
            return AddItemToOrderOutcome.Failure("الطلب غير موجود");

        // sp_add_order_item refuses these too - checked here so the screen can say it
        // before the user fills the whole form in.
        if (order.Status is OrderStatus.Delivered or OrderStatus.Cancelled)
            return AddItemToOrderOutcome.Failure("لا يمكن إضافة بند إلى طلب تم تسليمه أو إلغاؤه");

        var validation = await ValidateItemAsync(request);
        if (validation.Blank)
            return AddItemToOrderOutcome.Failure("أدخل بيانات البند أولًا");
        if (!validation.Valid)
            return AddItemToOrderOutcome.Invalid(validation.FieldErrors);

        // One item, but still a transaction: sp_add_order_item inserts the item and the
        // prescription goes in right after through sp_set_item_prescription, and trigger T3 can reject the whole thing if the frame was taken by
        // someone else in the meantime.
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        try
        {
            var itemId = await AddOrderItemAsync(orderId, validation.Item!);
            await transaction.CommitAsync();
            return AddItemToOrderOutcome.Success(itemId);
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex,
                "SQL error adding an item to order {OrderId}. ItemType={ItemType} Barcode={Barcode} SqlErrors={SqlErrors}",
                orderId, request.ItemType, request.FrameBarcode, StoredProcedureErrors.Describe(ex));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return AddItemToOrderOutcome.Failure(StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Unexpected error adding an item to order {OrderId}. ItemType={ItemType}", orderId, request.ItemType);

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return AddItemToOrderOutcome.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    private async Task<int> CreateOrderAsync(OrderDraft draft, Customer customer)
    {
        var orderIdParam = new SqlParameter("@p_order_id", SqlDbType.Int) { Direction = ParameterDirection.Output };

        // orders.customer_name is the name printed on THIS invoice, not the customer's own
        // name - a phone number can belong to one customer whose orders are each for a
        // different named person. A blank invoice name falls back to the customer's own name,
        // which is the normal path for a walk-in with no name typed (the customer is then
        // «زبون عابر»).
        var nameOnInvoice = string.IsNullOrWhiteSpace(draft.CustomerNameOnInvoice)
            ? customer.Name
            : draft.CustomerNameOnInvoice;

        await _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_create_order
                @invoice_number = @p_invoice_number,
                @customer_id    = @p_customer_id,
                @created_by     = @p_created_by,
                @customer_name  = @p_customer_name,
                @delivery_type  = @p_delivery_type,
                @doctor_id      = @p_doctor_id,
                @order_id       = @p_order_id OUTPUT
            """,
            new SqlParameter("@p_invoice_number", draft.InvoiceNumber),
            new SqlParameter("@p_customer_id", customer.CustomerId),
            new SqlParameter("@p_created_by", _currentUser.RequireUserId()),
            new SqlParameter("@p_customer_name", SqlDbType.NVarChar, 100) { Value = (object?)nameOnInvoice ?? DBNull.Value },
            new SqlParameter("@p_delivery_type", DeliveryTypeToDb(draft.DeliveryType)),
            new SqlParameter("@p_doctor_id", SqlDbType.Int) { Value = (object?)draft.DoctorId ?? DBNull.Value },
            orderIdParam);

        return (int)orderIdParam.Value!;
    }

    private async Task<int> AddOrderItemAsync(int orderId, OrderDraftItem item)
    {
        var itemIdParam = new SqlParameter("@p_item_id", SqlDbType.Int) { Direction = ParameterDirection.Output };

        await _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_add_order_item
                @order_id             = @p_order_id,
                @item_type            = @p_item_type,
                @frame_id             = @p_frame_id,
                @frame_agreed_price   = @p_frame_agreed_price,
                @external_frame_notes = @p_external_frame_notes,
                @lens_description     = @p_lens_description,
                @lens_sell_price      = @p_lens_sell_price,
                @lens_cost_price      = @p_lens_cost_price,
                @discount_reason      = @p_discount_reason,
                @item_id              = @p_item_id OUTPUT
            """,
            new SqlParameter("@p_order_id", orderId),
            new SqlParameter("@p_item_type", ItemTypeToDb(item.ItemType)),
            new SqlParameter("@p_frame_id", SqlDbType.Int) { Value = (object?)item.FrameId ?? DBNull.Value },
            new SqlParameter("@p_frame_agreed_price", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = item.FrameAgreedPrice },
            new SqlParameter("@p_external_frame_notes", SqlDbType.NVarChar, 200) { Value = (object?)item.ExternalFrameNotes ?? DBNull.Value },
            new SqlParameter("@p_lens_description", SqlDbType.NVarChar, 200) { Value = (object?)item.LensDescription ?? DBNull.Value },
            new SqlParameter("@p_lens_sell_price", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = item.LensSellPrice },
            new SqlParameter("@p_lens_cost_price", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = item.LensCostPrice },
            new SqlParameter("@p_discount_reason", SqlDbType.NVarChar, 200) { Value = (object?)item.Notes ?? DBNull.Value },
            itemIdParam);

        var itemId = (int)itemIdParam.Value!;

        // The left eye's own type, when it differs. sp_add_order_item is not given it (it
        // stays as it was); a parameterised UPDATE in the same transaction writes it, the same
        // way the type of glasses is written below.
        if (item.ItemType != OrderItemType.FrameOnly && item.LensDescriptionLeft is not null)
        {
            await _dbContext.Database.ExecuteSqlRawAsync(
                "UPDATE dbo.order_items SET lens_description_left = @p_left WHERE item_id = @p_item_id",
                new SqlParameter("@p_left", SqlDbType.NVarChar, 200) { Value = item.LensDescriptionLeft },
                new SqlParameter("@p_item_id", itemId));
        }

        // The prescription goes through its own procedure, the one place that checks its
        // limits - sp_add_order_item is no longer given the values. Same transaction as the
        // item, so an item never exists without the prescription the user typed for it.
        if (!item.IsEmpty)
            await PrescriptionProcedures.SetAsync(_dbContext, itemId, item);

        // Then the lenses' own choice, after the prescription it depends on: whether it is
        // ordered from a company, which one, and what the glasses are for. Same transaction,
        // so the order, its items and the lens order all exist or none does.
        if (item.ItemType != OrderItemType.FrameOnly && LensOrderRules.ShouldWrite(item, !item.IsEmpty))
        {
            await LensOrderProcedures.SetAsync(_dbContext, itemId, item.LensUse, item.LensOrderStatus!, item.LensEyes,
                item.LensSupplierId, _currentUser.RequireUserId());
        }

        return itemId;
    }

    // The only field the staff enters is the amount - payment_type is derived here, never
    // chosen by the user. This is the order's first payment by definition (the order is
    // being created in this same transaction), so it's either the full price or a deposit.
    private Task AddPaymentAsync(int orderId, decimal amount, decimal orderTotal, PaymentMethod method)
    {
        var paymentType = amount == orderTotal ? PaymentType.Full : PaymentType.Deposit;

        return _dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_add_payment
                @order_id       = @p_order_id,
                @amount         = @p_amount,
                @payment_type   = @p_payment_type,
                @payment_method = @p_payment_method,
                @received_by    = @p_received_by
            """,
            new SqlParameter("@p_order_id", orderId),
            new SqlParameter("@p_amount", SqlDbType.Decimal) { Precision = 10, Scale = 2, Value = amount },
            new SqlParameter("@p_payment_type", PaymentTypeToDb(paymentType)),
            new SqlParameter("@p_payment_method", PaymentMethodToDb(method)),
            new SqlParameter("@p_received_by", _currentUser.RequireUserId()));
    }

    // The same stored procedure OrderService.ExecUpdateStatusAsync calls - it stays the sole
    // authority on which transitions are allowed. The transition here is always sold ->
    // delivered, on an order created moments ago in this very transaction, so the SP's own
    // guards (valid transition, at least one active item) are already satisfied.
    private Task MarkDeliveredAsync(int orderId) =>
    _dbContext.Database.ExecuteSqlRawAsync(
        "EXEC sp_update_order_status @order_id=@p_order_id, @new_status=@p_new_status, @changed_by=@p_changed_by, @notes=@p_notes",
        new SqlParameter("@p_order_id", orderId),
        new SqlParameter("@p_new_status", "delivered"),
        new SqlParameter("@p_changed_by", _currentUser.RequireUserId()),
        new SqlParameter("@p_notes", SqlDbType.NVarChar, 500) { Value = "تسليم فوري" });

    // Best-effort cleanup - the NOT EXISTS guard means a customer this attempt just created
    // is only removed if it's still unused, so an existing customer (or the shared walk-in
    // row) can never be deleted by a failed order.
    private async Task TryDeleteOrphanCustomerAsync(int customerId)
    {
        try
        {
            await _dbContext.Database.ExecuteSqlRawAsync(
                "DELETE FROM customers WHERE customer_id = @p_customer_id AND NOT EXISTS (SELECT 1 FROM orders WHERE customer_id = @p_customer_id)",
                new SqlParameter("@p_customer_id", customerId));
        }
        catch (Exception ex)
        {
            // Non-fatal: a customer row left behind is harmless, and the order failure is
            // what the caller needs to hear about. Logged so the leftover is explainable.
            _logger.LogWarning(ex, "Could not clean up orphan customer {CustomerId} after a failed order commit.", customerId);
        }
    }

    // Substitutes the placeholder identity for a walk-in, so the rest of the flow never
    // has to special-case it. Anything the form happened to post is ignored when the walk-in
    // box is ticked - the placeholder is what gets saved, by definition.
    private static (string? Phone, string? Name) ResolveCustomerIdentity(bool isWalkIn, string? phone, string? name)
    {
        if (isWalkIn)
            return (WalkInCustomer.Phone, WalkInCustomer.Name);

        return (
            EgyptianMobile.Normalize(phone),
            string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    private async Task<(Customer Customer, bool IsNew)> ResolveOrCreateCustomerAsync(string? phone, string? name)
    {
        // Matching on phone is what lets a returning customer (and every walk-in) reuse an
        // existing row. With no phone there's nothing dependable to match on - names repeat
        // and get misspelled - so a name-only customer always gets a fresh row rather than
        // risking silently attaching this order to an unrelated person with the same name.
        // The wizard no longer produces one (no phone means walk-in, whose name goes on the
        // invoice only); this stays as the safe behaviour for any other caller.
        var customer = string.IsNullOrWhiteSpace(phone)
            ? null
            : await _dbContext.Customers.FirstOrDefaultAsync(c => c.Phone == phone);

        if (customer is null)
        {
            customer = new Customer
            {
                Phone = phone,
                Name = name,
                CreatedAt = DateTime.UtcNow
            };
            _dbContext.Customers.Add(customer);
            await _dbContext.SaveChangesAsync();
            return (customer, true);
        }

        // Never rename the shared walk-in row: this EF update bypasses the walk-in protection
        // in sp_update_customer, and every other walk-in order points at this row.
        if (!string.IsNullOrWhiteSpace(name) && name != customer.Name
            && !WalkInCustomer.IsWalkInPhone(customer.Phone))
        {
            customer.Name = name;
            await _dbContext.SaveChangesAsync();
        }

        return (customer, false);
    }

    private static string DeliveryTypeToDb(DeliveryType type) => type == DeliveryType.Immediate ? "immediate" : "normal";

    private static string ItemTypeToDb(OrderItemType type) => type switch
    {
        OrderItemType.FrameLenses => "frame_lenses",
        OrderItemType.FrameOnly => "frame_only",
        OrderItemType.LensesReplace => "lenses_replace",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static string PaymentTypeToDb(PaymentType type) => type switch
    {
        PaymentType.Deposit => "deposit",
        PaymentType.Final => "final",
        PaymentType.Full => "full",
        PaymentType.Refund => "refund",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static string PaymentMethodToDb(PaymentMethod method) => method == PaymentMethod.Visa ? "visa" : "cash";
}
