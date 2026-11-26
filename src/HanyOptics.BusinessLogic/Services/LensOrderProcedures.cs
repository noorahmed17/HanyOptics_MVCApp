using System.Data;
using HanyOptics.DataAccess.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HanyOptics.BusinessLogic.Services;

// The lens-order stored procedures, with their parameter lists written once. Like the
// prescription procedures, every one of them must run inside the caller's transaction: they
// lock the item and keep it locked until that transaction ends.
internal static class LensOrderProcedures
{
    // Type of glasses, status, eye and company of one item. A null lensUse or eyes leaves
    // what is stored as it is.
    public static Task SetAsync(HanyOpticsDbContext dbContext, int itemId, string? lensUse, string status,
        string? eyes, int? supplierId, int changedBy) =>
        dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_set_item_lens_order
                @item_id     = @p_item_id,
                @lens_use    = @p_lens_use,
                @status      = @p_status,
                @eyes        = @p_eyes,
                @supplier_id = @p_supplier_id,
                @changed_by  = @p_changed_by
            """,
            new SqlParameter("@p_item_id", itemId),
            Text("@p_lens_use", lensUse, 10),
            Text("@p_status", status, 10),
            Text("@p_eyes", eyes, 5),
            new SqlParameter("@p_supplier_id", SqlDbType.Int) { Value = (object?)supplierId ?? DBNull.Value },
            new SqlParameter("@p_changed_by", changedBy));

    // A re-order, or a switch of company after the lenses were already sent.
    public static Task AddLineAsync(HanyOpticsDbContext dbContext, int itemId, string? lensUse, string kind,
        string eyes, int supplierId, string reason, int createdBy) =>
        dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_add_lens_order_line
                @item_id     = @p_item_id,
                @lens_use    = @p_lens_use,
                @kind        = @p_kind,
                @eyes        = @p_eyes,
                @supplier_id = @p_supplier_id,
                @reason      = @p_reason,
                @created_by  = @p_created_by
            """,
            new SqlParameter("@p_item_id", itemId),
            Text("@p_lens_use", lensUse, 10),
            Text("@p_kind", kind, 10),
            Text("@p_eyes", eyes, 5),
            new SqlParameter("@p_supplier_id", supplierId),
            Text("@p_reason", reason, 200),
            new SqlParameter("@p_created_by", createdBy));

    public static Task CancelLineAsync(HanyOpticsDbContext dbContext, int lineId, int itemId, string reason, int cancelledBy) =>
        dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_cancel_lens_order_line
                @line_id      = @p_line_id,
                @item_id      = @p_item_id,
                @reason       = @p_reason,
                @cancelled_by = @p_cancelled_by
            """,
            new SqlParameter("@p_line_id", lineId),
            new SqlParameter("@p_item_id", itemId),
            Text("@p_reason", reason, 200),
            new SqlParameter("@p_cancelled_by", cancelledBy));

    // lines: "line_id:line_version" values joined by commas, exactly as the downloaded file
    // was made.
    public static Task MarkSentAsync(HanyOpticsDbContext dbContext, int supplierId, string lines, int sentBy) =>
        dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_mark_lens_order_lines_sent
                @supplier_id = @p_supplier_id,
                @lines       = @p_lines,
                @sent_by     = @p_sent_by
            """,
            new SqlParameter("@p_supplier_id", supplierId),
            new SqlParameter("@p_lines", SqlDbType.NVarChar, -1) { Value = lines },
            new SqlParameter("@p_sent_by", sentBy));

    private static SqlParameter Text(string name, string? value, int size) =>
        new(name, SqlDbType.NVarChar, size) { Value = (object?)value ?? DBNull.Value };
}
