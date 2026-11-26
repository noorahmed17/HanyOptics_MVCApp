using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace HanyOptics.BusinessLogic.Services;

// The single place a failure coming back from one of the stored procedures is turned into
// something a user - or someone reading a log after the fact - can act on. Every write
// path goes through here: the new-order wizard (NewOrderService), the order-detail edits
// and bulk status updates (OrderService), and the customer, inventory, supplier, expense
// and correction services.
//
// This is shared rather than copied for a concrete reason. The two order services each had
// their own copy of this logic, the copies drifted, and the stale one silently replaced
// real SP rejection messages with "حدث خطأ غير متوقع" - so a genuine, explainable failure
// looked like a bug in the app. Anything added here reaches every caller at once.
internal static class StoredProcedureErrors
{
    public const string GenericMessage = "حدث خطأ غير متوقع — حاول مرة أخرى";

    // SQL Server numbers its own messages below 50000; a message an SP raises itself
    // (RAISERROR with a message text, or THROW) is numbered 50000 or above. That is the
    // line between "written for staff" and "written for a DBA".
    private const int FirstUserDefinedErrorNumber = 50000;

    // Duplicate-key errors. 2627 = unique constraint, 2601 = unique index.
    private const int UniqueConstraintViolation = 2627;
    private const int UniqueIndexViolation = 2601;

    // The SPs raise business-rule failures via RAISERROR (e.g. "رقم الفاتورة مستخدم من
    // قبل", "الكمية المتاحة من الإطار غير كافية"). That Arabic text is written to be shown
    // to staff as-is, so it is passed through rather than re-worded or re-validated in C#.
    //
    // A single SqlException carries several SQL Server messages at once
    // (SqlException.Errors) - not just the one SqlException.Message happens to surface -
    // so the SP's own message can arrive next to SQL Server's: a timeout, a deadlock,
    // "transaction count mismatch" (266) or "uncommittable transaction" (3930). Only
    // messages numbered 50000 or above are shown; SQL Server's own are English and mean
    // nothing to staff, and they are in the log (see Describe) for whoever needs them.
    //
    // Two things get a fixed message instead: a raw unique-constraint violation, whose
    // message is English and unhelpful (it gets the caller's duplicateMessage), and the
    // case where filtering leaves nothing at all (it gets GenericMessage).
    //
    // duplicateMessage differs per caller on purpose: the wizard knows a collision can
    // only be the invoice number or a barcode and can say so, while the edit paths have no
    // equivalent field to name.
    public static string ToUserMessage(SqlException ex, string duplicateMessage)
    {
        if (ex.Number is UniqueConstraintViolation or UniqueIndexViolation)
            return duplicateMessage;

        var realMessages = ex.Errors
            .Cast<SqlError>()
            .Where(e => e.Number >= FirstUserDefinedErrorNumber)
            .Select(e => e.Message)
            .ToList();

        return realMessages.Count > 0 ? string.Join(" ", realMessages) : GenericMessage;
    }

    // Every message with its number, for the log. Unlike ToUserMessage this keeps SQL
    // Server's own messages: when reading a failure after the fact, knowing it was a
    // timeout, a deadlock or an inner SP rolling the transaction back is the whole point.
    public static string Describe(SqlException ex) =>
        string.Join(" | ", ex.Errors.Cast<SqlError>().Select(e => $"[{e.Number}] {e.Message}"));

    // The SPs manage their own BEGIN/COMMIT/ROLLBACK. When one of them rolls back from
    // inside our transaction the transaction is already doomed, so rolling it back again
    // can itself throw - which must not mask the original error. Still swallowed on
    // purpose, but logged, so a rollback that misbehaves is visible instead of silent.
    public static async Task SafeRollbackAsync(IDbContextTransaction transaction, ILogger logger)
    {
        try
        {
            await transaction.RollbackAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Rollback after a failed commit threw; the original error is reported instead.");
        }
    }
}
