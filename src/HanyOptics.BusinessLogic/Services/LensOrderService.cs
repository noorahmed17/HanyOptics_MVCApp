using System.Text.RegularExpressions;
using HanyOptics.BusinessLogic.Interfaces;
using HanyOptics.BusinessLogic.Models;
using HanyOptics.DataAccess.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HanyOptics.BusinessLogic.Services;

public class LensOrderService : ILensOrderService
{
    private const string DuplicateDataMessage = "بيانات مكررة";
    private const string StalePageMessage = "بيانات الصفحة قديمة. أغلق الطلب وافتحه من جديد ثم حاول مرة أخرى.";
    private const string StaleOrderPageMessage = "بيانات الصفحة قديمة. حدّث الصفحة ثم حاول مرة أخرى.";

    // "line id : 16 hex characters" - what vw_lens_order_pending.line_version looks like.
    private static readonly Regex TokenPattern = new(@"^[0-9]{1,9}:[0-9A-F]{16}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HanyOpticsDbContext _dbContext;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger<LensOrderService> _logger;

    public LensOrderService(HanyOpticsDbContext dbContext, ICurrentUser currentUser, ILogger<LensOrderService> logger)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _logger = logger;
    }

    // ── Reads ────────────────────────────────────────────────────────────

    public Task<IReadOnlyList<LensCompany>> GetCompaniesAsync() =>
        SqlReader.WithConnectionAsync<IReadOnlyList<LensCompany>>(_dbContext, async connection =>
            await SqlReader.QueryAsync(
                connection,
                "SELECT supplier_id, name FROM dbo.suppliers WHERE supplier_type = N'lenses' ORDER BY name;",
                r => new LensCompany(r.GetInt32(0), r.GetString(1))));

    public Task<int?> SuggestSupplierAsync(string? lensDescription)
    {
        var description = lensDescription?.Trim();
        if (string.IsNullOrEmpty(description) || description.Length > 200)
            return Task.FromResult<int?>(null);

        return SqlReader.WithConnectionAsync<int?>(_dbContext, async connection =>
        {
            // A type from the list has its own company: that is the answer. A name that is not in
            // the list, or a listed one with no company yet, falls back to where it was last ordered.
            var listed = await SqlReader.QueryAsync(
                connection,
                """
                SELECT t.supplier_id
                FROM dbo.lens_types t
                JOIN dbo.suppliers s ON s.supplier_id = t.supplier_id
                WHERE t.name = @description AND s.supplier_type = N'lenses';
                """,
                r => r.GetInt32(0),
                new SqlParameter("@description", System.Data.SqlDbType.NVarChar, 200) { Value = description });
            if (listed.Count > 0)
                return listed[0];

            var found = await SqlReader.QueryAsync(
                connection,
                """
                SELECT TOP (1) l.supplier_id
                FROM dbo.lens_order_lines l
                JOIN dbo.order_items i ON i.item_id = l.item_id
                JOIN dbo.suppliers s   ON s.supplier_id = l.supplier_id
                WHERE i.lens_description = @description
                  AND l.cancelled_at IS NULL
                  AND s.supplier_type = N'lenses'
                ORDER BY l.line_id DESC;
                """,
                r => r.GetInt32(0),
                new SqlParameter("@description", System.Data.SqlDbType.NVarChar, 200) { Value = description });
            return found.Count == 0 ? (int?)null : found[0];
        });
    }

    public Task<IReadOnlyDictionary<int, LensItemInfo>> GetItemInfosAsync(int orderId) =>
        SqlReader.WithConnectionAsync<IReadOnlyDictionary<int, LensItemInfo>>(_dbContext, async connection =>
        {
            var items = await SqlReader.QueryAsync(
                connection,
                "SELECT item_id, lens_use, lens_order_status FROM dbo.order_items WHERE order_id = @order_id;",
                r => (ItemId: r.GetInt32(0), Use: r.NullableString("lens_use"), Status: r.NullableString("lens_order_status")),
                new SqlParameter("@order_id", orderId));

            var lines = await SqlReader.QueryAsync(
                connection,
                """
                SELECT l.line_id, l.item_id, l.supplier_id, s.name, l.eyes, l.kind, l.reason, l.created_at,
                       l.sent_at, l.sent_via, l.cancelled_at, l.cancel_reason
                FROM dbo.lens_order_lines l
                JOIN dbo.order_items i ON i.item_id = l.item_id
                JOIN dbo.suppliers s   ON s.supplier_id = l.supplier_id
                WHERE i.order_id = @order_id
                ORDER BY l.line_id;
                """,
                r => new LensLineInfo
                {
                    LineId = r.GetInt32(0),
                    ItemId = r.GetInt32(1),
                    SupplierId = r.GetInt32(2),
                    SupplierName = r.GetString(3),
                    Eyes = r.GetString(4),
                    Kind = r.GetString(5),
                    Reason = r.NullableString("reason"),
                    CreatedAt = r.GetDateTime(7),
                    SentAt = r.NullableDateTime("sent_at"),
                    SentVia = r.NullableString("sent_via"),
                    CancelledAt = r.NullableDateTime("cancelled_at"),
                    CancelReason = r.NullableString("cancel_reason")
                },
                new SqlParameter("@order_id", orderId));

            return items.ToDictionary(
                i => i.ItemId,
                i => new LensItemInfo
                {
                    ItemId = i.ItemId,
                    LensUse = i.Use,
                    Status = i.Status,
                    Lines = lines.Where(l => l.ItemId == i.ItemId).ToList()
                });
        });

    public Task<IReadOnlyList<LensCompanyGroup>> GetPendingAsync() =>
        SqlReader.WithConnectionAsync<IReadOnlyList<LensCompanyGroup>>(_dbContext, async connection =>
        {
            // Versions first, rows second: a change landing in between leaves a row with an
            // older version than its data, and the button that sends it back is refused,
            // never the other way round.
            var versions = (await SqlReader.QueryAsync(
                    connection,
                    "SELECT DISTINCT item_id, dbo.fn_item_version(item_id) FROM dbo.vw_lens_order_pending;",
                    r => (ItemId: r.GetInt32(0), Version: r.IsDBNull(1) ? null : r.GetString(1))))
                .Where(v => v.Version is not null)
                .ToDictionary(v => v.ItemId, v => v.Version!);

            var rows = await SqlReader.QueryAsync(
                connection,
                """
                SELECT line_id, item_id, order_id, invoice_number, order_status, supplier_id, supplier_name, supplier_phone,
                       lens_description, lens_description_left, lens_use, eyes, kind, reason, created_at, has_prescription,
                       right_sphere, right_cylinder, right_axis, left_sphere, left_cylinder, left_axis,
                       add_power, is_ready, line_version
                FROM dbo.vw_lens_order_pending
                ORDER BY supplier_name, invoice_number, line_id;
                """,
                MapPendingLine(versions));

            return rows
                .GroupBy(r => r.SupplierId)
                .Select(g => new LensCompanyGroup
                {
                    SupplierId = g.Key,
                    Name = g.First().SupplierName,
                    Phone = g.First().SupplierPhone,
                    Lines = g.ToList()
                })
                .ToList();
        });

    private static Func<SqlDataReader, LensPendingLine> MapPendingLine(IReadOnlyDictionary<int, string> versions) => r =>
    {
        var itemId = r.GetInt32(r.GetOrdinal("item_id"));
        return new LensPendingLine
        {
            LineId = r.GetInt32(r.GetOrdinal("line_id")),
            ItemId = itemId,
            OrderId = r.GetInt32(r.GetOrdinal("order_id")),
            InvoiceNumber = r.GetString(r.GetOrdinal("invoice_number")),
            OrderStatus = r.GetString(r.GetOrdinal("order_status")),
            SupplierId = r.GetInt32(r.GetOrdinal("supplier_id")),
            SupplierName = r.GetString(r.GetOrdinal("supplier_name")),
            SupplierPhone = r.NullableString("supplier_phone"),
            LensDescription = r.NullableString("lens_description"),
            LensDescriptionLeft = r.NullableString("lens_description_left"),
            LensUse = r.NullableString("lens_use"),
            Eyes = r.GetString(r.GetOrdinal("eyes")),
            Kind = r.GetString(r.GetOrdinal("kind")),
            Reason = r.NullableString("reason"),
            CreatedAt = r.GetDateTime(r.GetOrdinal("created_at")),
            HasPrescription = r.GetBoolean(r.GetOrdinal("has_prescription")),
            RightSphere = NullableDecimal(r, "right_sphere"),
            RightCylinder = NullableDecimal(r, "right_cylinder"),
            RightAxis = r.NullableInt("right_axis"),
            LeftSphere = NullableDecimal(r, "left_sphere"),
            LeftCylinder = NullableDecimal(r, "left_cylinder"),
            LeftAxis = r.NullableInt("left_axis"),
            AddPower = NullableDecimal(r, "add_power"),
            IsReady = r.GetBoolean(r.GetOrdinal("is_ready")),
            LineVersion = r.GetString(r.GetOrdinal("line_version")),
            ItemVersion = versions.GetValueOrDefault(itemId)
        };
    };

    private static decimal? NullableDecimal(SqlDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? null : reader.GetDecimal(i);
    }

    // ── Writes on one item (the popup and the lens-orders page) ──────────

    public async Task<OperationResult> SaveItemAsync(int orderId, int itemId, string? seenVersion, LensOrderInput input)
    {
        if (string.IsNullOrWhiteSpace(seenVersion))
            return OperationResult.Failure(StalePageMessage);

        if (!LensOrderStatuses.IsValid(input.LensOrderStatus))
            return OperationResult.Failure("اختار حالة العدسات");

        var hasPrescription = await HasPrescriptionAsync(itemId);
        var problems = LensOrderRules.Validate(input, hasPrescription);
        if (problems.Count > 0)
            return OperationResult.Failure(string.Join(" — ", problems.Values.Distinct()));

        // A one-sided saved prescription decides the eye, whatever the box says. A null eye means
        // "leave as it is" for the procedure, so only an eye the form actually sent is replaced,
        // and never for lenses from the shelf.
        var eyes = input.LensEyes;
        if (eyes is not null && input.LensOrderStatus != LensOrderStatuses.Stock
            && await OnlyEyeAsync(itemId) is { } onlyEye)
            eyes = onlyEye;

        return await RunOnItemAsync("saving the lens order of an item", orderId, itemId, seenVersion,
            userId => LensOrderProcedures.SetAsync(_dbContext, itemId, input.LensUse, input.LensOrderStatus!,
                eyes, input.LensSupplierId, userId));
    }

    public async Task<OperationResult> AddLineAsync(int orderId, int itemId, string? seenVersion, string kind,
        string? lensUse, string? eyes, int? supplierId, string? reason)
    {
        if (string.IsNullOrWhiteSpace(seenVersion))
            return OperationResult.Failure(StalePageMessage);

        if (kind is not (LensLineKinds.Reorder or LensLineKinds.Switch))
            return OperationResult.Failure("نوع العملية غير صحيح.");
        if (supplierId is null)
            return OperationResult.Failure("اختار شركة العدسات.");
        if (string.IsNullOrWhiteSpace(reason))
            return OperationResult.Failure("اكتب السبب.");
        if (lensUse is not null && !LensUses.IsValid(lensUse))
            return OperationResult.Failure("اختار نوع النظارة.");
        if (eyes is not null && !LensEyes.IsValid(eyes))
            return OperationResult.Failure("اختار العين.");

        var cleanReason = reason.Trim();
        if (cleanReason.Length > 200)
            return OperationResult.Failure("السبب أطول من 200 حرف.");

        // A one-sided saved prescription decides the eye of the new line too.
        var lineEyes = await OnlyEyeAsync(itemId) ?? eyes ?? LensEyes.Both;
        return await RunOnItemAsync("adding a lens order line", orderId, itemId, seenVersion,
            userId => LensOrderProcedures.AddLineAsync(_dbContext, itemId, lensUse, kind, lineEyes,
                supplierId.Value, cleanReason, userId));
    }

    public async Task<OperationResult> ChangeCompanyAsync(int orderId, int itemId, string? seenVersion, int supplierId)
    {
        if (string.IsNullOrWhiteSpace(seenVersion))
            return OperationResult.Failure(StaleOrderPageMessage);

        // Type of glasses and eye stay as they are (null): only the company moves.
        return await RunOnItemAsync("changing the company of a lens order line", orderId, itemId, seenVersion,
            userId => LensOrderProcedures.SetAsync(_dbContext, itemId, null, LensOrderStatuses.Order, null, supplierId, userId));
    }

    public async Task<OperationResult> RemoveLineAsync(int orderId, int itemId, string? seenVersion, int lineId, string? reason)
    {
        if (string.IsNullOrWhiteSpace(seenVersion))
            return OperationResult.Failure(StaleOrderPageMessage);
        if (string.IsNullOrWhiteSpace(reason))
            return OperationResult.Failure("اكتب سبب إزالة السطر.");

        var cleanReason = reason.Trim();
        if (cleanReason.Length > 200)
            return OperationResult.Failure("السبب أطول من 200 حرف.");
        return await RunOnItemAsync("removing a lens order line", orderId, itemId, seenVersion,
            userId => LensOrderProcedures.CancelLineAsync(_dbContext, lineId, itemId, cleanReason, userId));
    }

    // Lock the item and check its version first, then do the write, all in one transaction
    // of its own - the same shape as OrderService.SavePrescriptionAsync.
    private async Task<OperationResult> RunOnItemAsync(string action, int orderId, int itemId, string seenVersion,
        Func<int, Task> write)
    {
        var userId = _currentUser.RequireUserId();
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        try
        {
            await PrescriptionProcedures.LockForEditAsync(_dbContext, itemId, orderId, seenVersion);
            await write(userId);

            await transaction.CommitAsync();
            return OperationResult.Success();
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "SQL error while {Action}. OrderId={OrderId} ItemId={ItemId} SqlErrors={SqlErrors}",
                action, orderId, itemId, StoredProcedureErrors.Describe(ex));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while {Action}. OrderId={OrderId} ItemId={ItemId}", action, orderId, itemId);

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    private Task<bool> HasPrescriptionAsync(int itemId) =>
        SqlReader.WithConnectionAsync(_dbContext, async connection =>
        {
            var rows = await SqlReader.QueryAsync(
                connection,
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.prescriptions WHERE item_id = @item_id) THEN 1 ELSE 0 END;",
                r => r.GetInt32(0) == 1,
                new SqlParameter("@item_id", itemId));
            return rows.FirstOrDefault();
        });

    // The eye a one-sided saved prescription is for (the one-sided case of PrescriptionInput.WrittenEyes): only the right
    // side written -> right, only the left -> left, both sides or no prescription -> null.
    // ADD and PD belong to both eyes, so they do not count. The same rule is in SQL in
    // sp_set_item_prescription and sp_add_lens_order_line (P3h_OneEye.sql).
    private Task<string?> OnlyEyeAsync(int itemId) =>
        SqlReader.WithConnectionAsync<string?>(_dbContext, async connection =>
        {
            var rows = await SqlReader.QueryAsync(
                connection,
                @"SELECT CASE WHEN COALESCE(right_sphere, right_cylinder, right_near_sphere, right_near_cylinder) IS NOT NULL
                                OR right_axis IS NOT NULL OR right_near_axis IS NOT NULL THEN 1 ELSE 0 END,
                         CASE WHEN COALESCE(left_sphere, left_cylinder, left_near_sphere, left_near_cylinder) IS NOT NULL
                                OR left_axis IS NOT NULL OR left_near_axis IS NOT NULL THEN 1 ELSE 0 END
                  FROM dbo.prescriptions WHERE item_id = @item_id;",
                r => (Right: r.GetInt32(0) == 1, Left: r.GetInt32(1) == 1),
                new SqlParameter("@item_id", itemId));
            if (rows.Count == 0)
                return null;
            var (right, left) = rows[0];
            return right && !left ? LensEyes.Right : left && !right ? LensEyes.Left : null;
        });

    // ── The file and «تم الإرسال» ─────────────────────────────────────────

    public async Task<LensExportOutcome> PrepareExportAsync(int supplierId, IReadOnlyList<string> tokens)
    {
        var parsed = ParseTokens(tokens);
        if (parsed is null)
            return LensExportOutcome.Failure("بيانات طلبية الشركة غير صحيحة. حدّث الصفحة وجرّب تاني.");

        var groups = await GetPendingAsync();
        var group = groups.FirstOrDefault(g => g.SupplierId == supplierId);
        if (group is null)
            return LensExportOutcome.Failure(StaleOrderPageMessage);

        var chosen = new List<LensPendingLine>();
        foreach (var (lineId, version) in parsed)
        {
            var line = group.Lines.FirstOrDefault(l => l.LineId == lineId);

            // A line gone, moved, sent, incomplete or changed since the page was drawn: the
            // file would not be what the page showed, so nothing is made.
            if (line is null || !line.IsReady || line.LineVersion != version)
                return LensExportOutcome.Failure("طلبية الشركة اتغيّرت (سطر اتشال أو اتنقل أو اتبعت أو الكشف أو الوصف اتعدّل). حدّث الصفحة وراجعها، وبعدين نزّل الملف.");

            chosen.Add(line);
        }

        return new LensExportOutcome { Succeeded = true, SupplierName = group.Name, Lines = chosen };
    }

    public async Task<OperationResult> MarkSentAsync(int supplierId, IReadOnlyList<string> tokens)
    {
        var parsed = ParseTokens(tokens);
        if (parsed is null)
            return OperationResult.Failure("بيانات طلبية الشركة غير صحيحة. حدّث الصفحة ونزّل الملف من جديد.");

        var userId = _currentUser.RequireUserId();
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        try
        {
            await LensOrderProcedures.MarkSentAsync(_dbContext, supplierId, string.Join(',', tokens), userId);

            await transaction.CommitAsync();
            return OperationResult.Success();
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "SQL error marking lens order lines sent. SupplierId={SupplierId} SqlErrors={SqlErrors}",
                supplierId, StoredProcedureErrors.Describe(ex));

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.ToUserMessage(ex, DuplicateDataMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error marking lens order lines sent. SupplierId={SupplierId}", supplierId);

            await StoredProcedureErrors.SafeRollbackAsync(transaction, _logger);
            return OperationResult.Failure(StoredProcedureErrors.GenericMessage);
        }
    }

    // Strict: every value must be exactly "number:16 hex", with no line twice. Anything else
    // is refused whole rather than skipped, so a damaged list can never shrink silently.
    private static List<(int LineId, string Version)>? ParseTokens(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
            return null;

        var result = new List<(int, string)>();
        foreach (var token in tokens)
        {
            if (string.IsNullOrEmpty(token) || !TokenPattern.IsMatch(token))
                return null;

            var colon = token.IndexOf(':');
            result.Add((int.Parse(token[..colon]), token[(colon + 1)..]));
        }

        return result.Select(r => r.Item1).Distinct().Count() == result.Count ? result : null;
    }
}
