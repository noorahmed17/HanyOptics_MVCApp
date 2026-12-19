using System.Data;
using HanyOptics.BusinessLogic.Interfaces;
using HanyOptics.BusinessLogic.Models;
using HanyOptics.DataAccess.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using static HanyOptics.BusinessLogic.Services.SqlReader;

namespace HanyOptics.BusinessLogic.Services;

// Parameterised SQL rather than stored procedures for the three inserts: suppliers,
// purchase_invoices and purchase_returns carry no triggers and the deployed module ships no
// procedure for them, so the checks a procedure would make are made here instead.
public class SupplierService : ISupplierService
{
    // How far back a company's account is shown on the suppliers page (business days).
    // This is the only place to change it.
    // The amount owed is still computed over the whole account (vw_supplier_balances).
    private const int HistoryDays = 45;

    private readonly HanyOpticsDbContext _dbContext;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger<SupplierService> _logger;

    public SupplierService(HanyOpticsDbContext dbContext, ICurrentUser currentUser, ILogger<SupplierService> logger)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _logger = logger;
    }

    public Task<IReadOnlyList<SupplierBalance>> ListAsync(string? type = null) =>
    WithConnectionAsync<IReadOnlyList<SupplierBalance>>(_dbContext, async connection =>
        // Owed first, largest first - that is the order someone deciding who to pay
        // reads the list in.
        await QueryAsync(connection,
            "SELECT * FROM dbo.vw_supplier_balances WHERE (@type IS NULL OR supplier_type = @type) ORDER BY CASE WHEN balance_due > 0 THEN 0 ELSE 1 END, balance_due DESC, name;",
            MapBalance,
            NVarChar("@type", type, 10)));

    public Task<IReadOnlyList<SupplierOption>> GetOptionsAsync() =>
        WithConnectionAsync<IReadOnlyList<SupplierOption>>(_dbContext, async connection =>
            await QueryAsync(connection,
                "SELECT supplier_id, name FROM dbo.suppliers ORDER BY name;",
                r => new SupplierOption(r.GetInt32(0), r.GetString(1))));

    public Task<SupplierDetail?> GetAsync(int supplierId) =>
        WithConnectionAsync(_dbContext, async connection =>
        {
            var id = new SqlParameter("@id", supplierId);

            var balance = (await QueryAsync(connection,
                "SELECT * FROM dbo.vw_supplier_balances WHERE supplier_id = @id;", MapBalance, id)).FirstOrDefault();
            if (balance is null)
                return null;

            string? notes;
            await using (var command = Command(connection, "SELECT notes FROM dbo.suppliers WHERE supplier_id = @id;",
                             new SqlParameter("@id", supplierId)))
                notes = await command.ExecuteScalarAsync() as string;

            // First business day shown. Worked out once, here, so the invoice list and the
            // history below cut at the same day (the 06:00 cutoff lives in fn_business_date only).
            DateTime from;
            await using (var command = Command(connection,
                             "SELECT CAST(DATEADD(day, -@days, dbo.fn_business_date(SYSDATETIME())) AS DATETIME2);",
                             new SqlParameter("@days", HistoryDays)))
                from = (DateTime)(await command.ExecuteScalarAsync())!;

            // The invoices of the window, plus any invoice a return shown in the history is tied
            // to: the edit-return list must offer it, or saving the return would unlink it.
            var invoices = await QueryAsync(connection,
                """
                SELECT purchase_id, purchase_date, total_amount, notes, stated_balance, system_balance_at_entry
                FROM dbo.purchase_invoices
                WHERE supplier_id = @id
                  AND (purchase_date >= @from
                       OR purchase_id IN (SELECT purchase_id FROM dbo.purchase_returns
                                          WHERE supplier_id = @id AND purchase_id IS NOT NULL AND return_date >= @from))
                ORDER BY purchase_date DESC, purchase_id DESC;
                """,
                MapInvoice,
                new SqlParameter("@id", supplierId),
                new SqlParameter("@from", SqlDbType.Date) { Value = from });

            // The page's balance check reads the supplier's last printed balance, however old
            // that invoice is, so it is fetched on its own rather than from the window above.
            var lastCheck = (await QueryAsync(connection,
                """
                SELECT TOP (1) purchase_id, purchase_date, total_amount, notes, stated_balance, system_balance_at_entry
                FROM dbo.purchase_invoices
                WHERE supplier_id = @id AND stated_balance IS NOT NULL AND system_balance_at_entry IS NOT NULL
                ORDER BY purchase_date DESC, purchase_id DESC;
                """,
                MapInvoice,
                new SqlParameter("@id", supplierId))).FirstOrDefault();

            // The same three sources vw_supplier_balances sums, listed line by line, but only the
            // last HistoryDays days. The balance comes from vw_supplier_balances over the whole
            // account, so it is not the sum of these lines.
            var history = await QueryAsync(connection,
                """
                SELECT d, kind, amount, note, inv_date, inv_amount, inv_note, row_id, link_id, stated, mine, entered_today FROM (
                    SELECT CAST(purchase_date AS DATETIME2) AS d, created_at AS seq, N'invoice' AS kind, total_amount AS amount, notes AS note,
                           CAST(NULL AS DATETIME2) AS inv_date, CAST(NULL AS DECIMAL(10,2)) AS inv_amount, CAST(NULL AS NVARCHAR(500)) AS inv_note,
                           purchase_id AS row_id, CAST(NULL AS INT) AS link_id, stated_balance AS stated,
                           CAST(CASE WHEN created_by = @me THEN 1 ELSE 0 END AS BIT) AS mine,
                           CAST(CASE WHEN dbo.fn_business_date(created_at) = dbo.fn_business_date(SYSDATETIME()) THEN 1 ELSE 0 END AS BIT) AS entered_today
                    FROM dbo.purchase_invoices WHERE supplier_id = @id AND purchase_date >= @from
                    UNION ALL
                    -- A return tied to an invoice brings that invoice along, so the line can say which one.
                    SELECT CAST(r.return_date AS DATETIME2), r.created_at, N'return', r.amount, r.notes,
                           CAST(i.purchase_date AS DATETIME2), i.total_amount, i.notes,
                           r.return_id, r.purchase_id, NULL,
                           CAST(CASE WHEN r.created_by = @me THEN 1 ELSE 0 END AS BIT),
                           CAST(CASE WHEN dbo.fn_business_date(r.created_at) = dbo.fn_business_date(SYSDATETIME()) THEN 1 ELSE 0 END AS BIT)
                    FROM dbo.purchase_returns r
                    LEFT JOIN dbo.purchase_invoices i ON i.purchase_id = r.purchase_id
                    WHERE r.supplier_id = @id AND r.return_date >= @from
                    UNION ALL
                    -- The business day (06:00 cutoff), like invoices and returns: a payment made at 02:00
                    -- shows on the day whose daily close counts it, not on the next calendar day.
                    -- A payment is fixed from حركة الدرج or التصحيحات, so it is never offered for editing here.
                    SELECT CAST(dbo.fn_business_date(paid_at) AS DATETIME2), created_at, N'payment', amount, ISNULL(description, category),
                           NULL, NULL, NULL,
                           expense_id, NULL, NULL, CAST(0 AS BIT), CAST(0 AS BIT)
                    FROM dbo.expenses WHERE supplier_id = @id AND entry_type = N'expense' AND cancelled_at IS NULL
                      AND dbo.fn_business_date(paid_at) >= @from
                ) h
                ORDER BY d DESC, seq DESC;
                """,
                r => new SupplierLedgerEntry
                {
                    Date = r.GetDateTime(0),
                    Kind = r.GetString(1),
                    Amount = r.GetDecimal(2),
                    Note = r.IsDBNull(3) ? null : r.GetString(3),
                    FromInvoiceDate = r.IsDBNull(4) ? null : r.GetDateTime(4),
                    FromInvoiceAmount = r.IsDBNull(5) ? null : r.GetDecimal(5),
                    FromInvoiceNote = r.IsDBNull(6) ? null : r.GetString(6),
                    Id = r.GetInt32(7),
                    PurchaseId = r.IsDBNull(8) ? null : r.GetInt32(8),
                    StatedBalance = r.IsDBNull(9) ? null : r.GetDecimal(9),
                    Mine = r.GetBoolean(10),
                    EnteredToday = r.GetBoolean(11)
                },
                new SqlParameter("@id", supplierId),
                new SqlParameter("@me", _currentUser.RequireUserId()),
                new SqlParameter("@from", SqlDbType.Date) { Value = from });

            return new SupplierDetail { Balance = balance, Notes = notes, Invoices = invoices, LastCheck = lastCheck, HistoryDays = HistoryDays, History = history };
        });

    public async Task<CreateOutcome> CreateAsync(CreateSupplierRequest request)
    {
        var name = Clean(request.Name);
        if (name is null)
            return CreateOutcome.Failure("أدخل اسم المورد.");

        try
        {
            var idParam = new SqlParameter("@p_id", SqlDbType.Int) { Direction = ParameterDirection.Output };

            // The name check and the insert run as one batch, so two people adding the same
            // supplier at the same moment cannot both get through.
            await _dbContext.Database.ExecuteSqlRawAsync(
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                IF EXISTS (SELECT 1 FROM dbo.suppliers WITH (UPDLOCK, HOLDLOCK) WHERE name = @p_name)
                BEGIN
                    ROLLBACK TRANSACTION;
                    THROW 50000, N'يوجد مورد بهذا الاسم بالفعل.', 1;
                END
                INSERT INTO dbo.suppliers (name, phone, notes, supplier_type) VALUES (@p_name, @p_phone, @p_notes, @p_type);
                SET @p_id = CAST(SCOPE_IDENTITY() AS INT);
                COMMIT TRANSACTION;
                """,
                NVarChar("@p_name", name, 100),
                NVarChar("@p_phone", Clean(request.Phone), 20),
                NVarChar("@p_notes", Clean(request.Notes), 500),
                NVarChar("@p_type", request.SupplierType == SupplierTypes.Lenses ? SupplierTypes.Lenses : SupplierTypes.Frames, 10),
                idParam);

            return CreateOutcome.Success((int)idParam.Value!);
        }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "SQL error creating supplier {Name}. SqlErrors={SqlErrors}", name, StoredProcedureErrors.Describe(ex));
            return CreateOutcome.Failure(StoredProcedureErrors.ToUserMessage(ex, "يوجد مورد بهذا الاسم بالفعل."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error creating supplier {Name}.", name);
            return CreateOutcome.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    public Task<OperationResult> AddInvoiceAsync(SupplierInvoiceRequest request)
    {
        if (request.Amount is null or <= 0)
            return Task.FromResult(OperationResult.Failure("أدخل قيمة الفاتورة."));

        return RunAsync("adding purchase invoice", request.SupplierId,
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.suppliers WHERE supplier_id = @p_supplier)
                THROW 50000, N'المورد غير موجود.', 1;
            -- What the account comes to once this invoice is in, kept beside the balance the
            -- supplier printed on it, so a return or payment nobody entered shows as a gap.
            DECLARE @after DECIMAL(12,2) =
                ISNULL((SELECT balance_due FROM dbo.vw_supplier_balances WHERE supplier_id = @p_supplier), 0) + @p_amount;
            INSERT INTO dbo.purchase_invoices (supplier_id, purchase_date, total_amount, notes, created_by, stated_balance, system_balance_at_entry)
            VALUES (@p_supplier, ISNULL(@p_date, dbo.fn_business_date(SYSDATETIME())), @p_amount, @p_notes, @p_user,
                    @p_stated, CASE WHEN @p_stated IS NULL THEN NULL ELSE @after END);
            """,
            new SqlParameter("@p_supplier", request.SupplierId),
            new SqlParameter("@p_date", SqlDbType.Date) { Value = request.PurchaseDate.HasValue ? request.PurchaseDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value },
            Money("@p_amount", request.Amount),
            NVarChar("@p_notes", Clean(request.Notes), 500),
            new SqlParameter("@p_user", _currentUser.RequireUserId()),
            Money("@p_stated", request.StatedBalance));
    }

    public Task<OperationResult> AddReturnAsync(SupplierReturnRequest request)
    {
        if (request.Amount is null or <= 0)
            return Task.FromResult(OperationResult.Failure("أدخل قيمة المرتجع."));

        return RunAsync("adding purchase return", request.SupplierId,
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.suppliers WHERE supplier_id = @p_supplier)
                THROW 50000, N'المورد غير موجود.', 1;
            -- A return tied to an invoice must be tied to one of this supplier's invoices;
            -- the foreign key alone would accept another supplier's.
            IF @p_purchase IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM dbo.purchase_invoices WHERE purchase_id = @p_purchase AND supplier_id = @p_supplier)
                THROW 50000, N'الفاتورة المختارة لا تخص هذا المورد.', 1;
            INSERT INTO dbo.purchase_returns (supplier_id, purchase_id, return_date, amount, notes, created_by)
            VALUES (@p_supplier, @p_purchase, ISNULL(@p_date, dbo.fn_business_date(SYSDATETIME())), @p_amount, @p_notes, @p_user);
            """,
            new SqlParameter("@p_supplier", request.SupplierId),
            IntParam("@p_purchase", request.PurchaseId),
            new SqlParameter("@p_date", SqlDbType.Date) { Value = request.ReturnDate.HasValue ? request.ReturnDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value },
            Money("@p_amount", request.Amount),
            NVarChar("@p_notes", Clean(request.Notes), 500),
            new SqlParameter("@p_user", _currentUser.RequireUserId()));
    }

    // The four corrections below run through stored procedures (v21), which check who may
    // fix what, keep the before/after in corrections_log, and re-work the balance check.
    public Task<OperationResult> UpdateInvoiceAsync(UpdateSupplierInvoiceRequest request, bool ownTodayOnly)
    {
        if (request.Amount is null or <= 0)
            return Task.FromResult(OperationResult.Failure("أدخل قيمة الفاتورة."));
        if (string.IsNullOrWhiteSpace(request.Reason))
            return Task.FromResult(OperationResult.Failure("اكتب سبب التعديل."));

        return RunAsync("updating purchase invoice", request.SupplierId,
            """
            EXEC dbo.sp_update_purchase_invoice
                @purchase_id    = @p_purchase,
                @supplier_id    = @p_supplier,
                @amount         = @p_amount,
                @changed_by     = @p_user,
                @reason         = @p_reason,
                @purchase_date  = @p_date,
                @notes          = @p_notes,
                @stated_balance = @p_stated,
                @own_today_only = @p_own
            """,
            new SqlParameter("@p_purchase", request.PurchaseId),
            new SqlParameter("@p_supplier", request.SupplierId),
            Money("@p_amount", request.Amount),
            new SqlParameter("@p_user", _currentUser.RequireUserId()),
            NVarChar("@p_reason", Clean(request.Reason), 500),
            new SqlParameter("@p_date", SqlDbType.Date) { Value = request.PurchaseDate.HasValue ? request.PurchaseDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value },
            NVarChar("@p_notes", Clean(request.Notes), 500),
            Money("@p_stated", request.StatedBalance),
            new SqlParameter("@p_own", ownTodayOnly));
    }

    public Task<OperationResult> DeleteInvoiceAsync(DeleteSupplierEntryRequest request, bool ownTodayOnly)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            return Task.FromResult(OperationResult.Failure("اكتب سبب الحذف."));

        return RunAsync("deleting purchase invoice", request.SupplierId,
            "EXEC dbo.sp_delete_purchase_invoice @purchase_id = @p_id, @changed_by = @p_user, @reason = @p_reason, @own_today_only = @p_own",
            new SqlParameter("@p_id", request.EntryId),
            new SqlParameter("@p_user", _currentUser.RequireUserId()),
            NVarChar("@p_reason", Clean(request.Reason), 500),
            new SqlParameter("@p_own", ownTodayOnly));
    }

    public Task<OperationResult> UpdateReturnAsync(UpdateSupplierReturnRequest request, bool ownTodayOnly)
    {
        if (request.Amount is null or <= 0)
            return Task.FromResult(OperationResult.Failure("أدخل قيمة المرتجع."));
        if (string.IsNullOrWhiteSpace(request.Reason))
            return Task.FromResult(OperationResult.Failure("اكتب سبب التعديل."));

        return RunAsync("updating purchase return", request.SupplierId,
            """
            EXEC dbo.sp_update_purchase_return
                @return_id      = @p_return,
                @amount         = @p_amount,
                @changed_by     = @p_user,
                @reason         = @p_reason,
                @return_date    = @p_date,
                @purchase_id    = @p_purchase,
                @notes          = @p_notes,
                @own_today_only = @p_own
            """,
            new SqlParameter("@p_return", request.ReturnId),
            Money("@p_amount", request.Amount),
            new SqlParameter("@p_user", _currentUser.RequireUserId()),
            NVarChar("@p_reason", Clean(request.Reason), 500),
            new SqlParameter("@p_date", SqlDbType.Date) { Value = request.ReturnDate.HasValue ? request.ReturnDate.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value },
            IntParam("@p_purchase", request.PurchaseId),
            NVarChar("@p_notes", Clean(request.Notes), 500),
            new SqlParameter("@p_own", ownTodayOnly));
    }

    public Task<OperationResult> DeleteReturnAsync(DeleteSupplierEntryRequest request, bool ownTodayOnly)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            return Task.FromResult(OperationResult.Failure("اكتب سبب الحذف."));

        return RunAsync("deleting purchase return", request.SupplierId,
            "EXEC dbo.sp_delete_purchase_return @return_id = @p_id, @changed_by = @p_user, @reason = @p_reason, @own_today_only = @p_own",
            new SqlParameter("@p_id", request.EntryId),
            new SqlParameter("@p_user", _currentUser.RequireUserId()),
            NVarChar("@p_reason", Clean(request.Reason), 500),
            new SqlParameter("@p_own", ownTodayOnly));
    }

    private async Task<OperationResult> RunAsync(string what, int supplierId, string sql, params SqlParameter[] parameters)
    {
        try
        {
            await _dbContext.Database.ExecuteSqlRawAsync(sql, parameters);
            return OperationResult.Success();
        }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "SQL error {What} for supplier {SupplierId}. SqlErrors={SqlErrors}",
                what, supplierId, StoredProcedureErrors.Describe(ex));
            return OperationResult.Failure(StoredProcedureErrors.ToUserMessage(ex, "بيانات مكررة"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error {What} for supplier {SupplierId}.", what, supplierId);
            return OperationResult.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    private static SupplierInvoiceOption MapInvoice(SqlDataReader r) => new()
    {
        PurchaseId = r.GetInt32(0),
        PurchaseDate = DateOnly.FromDateTime(r.GetDateTime(1)),
        Amount = r.GetDecimal(2),
        Notes = r.IsDBNull(3) ? null : r.GetString(3),
        StatedBalance = r.IsDBNull(4) ? null : r.GetDecimal(4),
        SystemBalanceAtEntry = r.IsDBNull(5) ? null : r.GetDecimal(5)
    };

    private static SupplierBalance MapBalance(SqlDataReader r) => new()
    {
        SupplierId = r.GetInt32(r.GetOrdinal("supplier_id")),
        Name = r.GetString(r.GetOrdinal("name")),
        Phone = r.NullableString("phone"),
        TotalInvoiced = r.Decimal("total_invoiced"),
        TotalReturned = r.Decimal("total_returned"),
        TotalPaid = r.Decimal("total_paid"),
        BalanceDue = r.Decimal("balance_due"),
        SupplierType = r.GetString(r.GetOrdinal("supplier_type"))
    };
}
