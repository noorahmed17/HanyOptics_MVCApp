using System.Data;
using HanyOptics.BusinessLogic.Models;
using HanyOptics.DataAccess.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HanyOptics.BusinessLogic.Services;

// The two stored-procedure calls both OrderService (the popup's الكشف button) and
// NewOrderService (a new item's prescription) make, kept in one place so the parameter list
// of sp_set_item_prescription is written once. Both must run inside the caller's
// transaction - the procedures lock the item and keep it locked until that transaction ends.
internal static class PrescriptionProcedures
{
    // Locks the item and refuses (RAISERROR) when the user's page is out of date - the
    // item's version is no longer the one the page was drawn from - or when the item is not
    // one of the order the page showed. First call of every edit of an existing item.
    public static Task LockForEditAsync(HanyOpticsDbContext dbContext, int itemId, int orderId, string seenVersion) =>
        dbContext.Database.ExecuteSqlRawAsync(
            "EXEC sp_lock_item_for_edit @item_id = @p_item_id, @seen_version = @p_seen_version, @order_id = @p_order_id",
            new SqlParameter("@p_item_id", itemId),
            new SqlParameter("@p_seen_version", SqlDbType.VarChar, 16) { Value = seenVersion },
            new SqlParameter("@p_order_id", orderId));

    // Saves the prescription, or clears it when every value is empty.
    public static Task SetAsync(HanyOpticsDbContext dbContext, int itemId, PrescriptionInput rx) =>
        dbContext.Database.ExecuteSqlRawAsync(
            """
            EXEC sp_set_item_prescription
                @item_id             = @p_item_id,
                @right_sphere        = @p_right_sphere,
                @right_cylinder      = @p_right_cylinder,
                @right_axis          = @p_right_axis,
                @left_sphere         = @p_left_sphere,
                @left_cylinder       = @p_left_cylinder,
                @left_axis           = @p_left_axis,
                @add_power           = @p_add_power,
                @right_near_sphere   = @p_right_near_sphere,
                @right_near_cylinder = @p_right_near_cylinder,
                @right_near_axis     = @p_right_near_axis,
                @left_near_sphere    = @p_left_near_sphere,
                @left_near_cylinder  = @p_left_near_cylinder,
                @left_near_axis      = @p_left_near_axis,
                @pd                  = @p_pd,
                @near_pd             = @p_near_pd
            """,
            new SqlParameter("@p_item_id", itemId),
            Power("@p_right_sphere", rx.RightSphere),
            Power("@p_right_cylinder", rx.RightCylinder),
            Axis("@p_right_axis", rx.RightAxis),
            Power("@p_left_sphere", rx.LeftSphere),
            Power("@p_left_cylinder", rx.LeftCylinder),
            Axis("@p_left_axis", rx.LeftAxis),
            Power("@p_add_power", rx.AddPower),
            Power("@p_right_near_sphere", rx.RightNearSphere),
            Power("@p_right_near_cylinder", rx.RightNearCylinder),
            Axis("@p_right_near_axis", rx.RightNearAxis),
            Power("@p_left_near_sphere", rx.LeftNearSphere),
            Power("@p_left_near_cylinder", rx.LeftNearCylinder),
            Axis("@p_left_near_axis", rx.LeftNearAxis),
            Pd("@p_pd", rx.Pd),
            Pd("@p_near_pd", rx.NearPd));

    private static SqlParameter Power(string name, decimal? value) =>
        new(name, SqlDbType.Decimal) { Precision = 5, Scale = 2, Value = (object?)value ?? DBNull.Value };

    private static SqlParameter Axis(string name, int? value) =>
        new(name, SqlDbType.Int) { Value = (object?)value ?? DBNull.Value };

    private static SqlParameter Pd(string name, decimal? value) =>
        new(name, SqlDbType.Decimal) { Precision = 5, Scale = 1, Value = (object?)value ?? DBNull.Value };
}
