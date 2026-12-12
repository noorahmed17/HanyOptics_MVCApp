using HanyOptics.DataAccess.Persistence;
using Microsoft.Data.SqlClient;

namespace HanyOptics.BusinessLogic.Services;

// Rules about the lens types in dbo.lens_types that more than one service needs.
internal static class LensTypeRules
{
    // An item with a different type for each eye is ordered from ONE company, so both types must
    // belong to the same one. Returns the message to show when both types are in the list, both
    // have a company (a lens company, like the suggestion) and the companies differ; null otherwise.
    // A type that is not in the list, or has no company yet, cannot be judged and is let through.
    public static Task<string?> DifferentCompaniesErrorAsync(HanyOpticsDbContext dbContext, string rightType, string leftType)
    {
        return SqlReader.WithConnectionAsync<string?>(dbContext, async connection =>
        {
            var rows = await SqlReader.QueryAsync(
                connection,
                """
                SELECT TOP (1) r.name, rs.name, l.name, ls.name
                FROM dbo.lens_types r
                JOIN dbo.suppliers rs ON rs.supplier_id = r.supplier_id AND rs.supplier_type = N'lenses'
                CROSS JOIN dbo.lens_types l
                JOIN dbo.suppliers ls ON ls.supplier_id = l.supplier_id AND ls.supplier_type = N'lenses'
                WHERE r.name = @right AND l.name = @left AND r.supplier_id <> l.supplier_id;
                """,
                reader => (Right: reader.GetString(0), RightCompany: reader.GetString(1), Left: reader.GetString(2), LeftCompany: reader.GetString(3)),
                new SqlParameter("@right", System.Data.SqlDbType.NVarChar, 200) { Value = rightType },
                new SqlParameter("@left", System.Data.SqlDbType.NVarChar, 200) { Value = leftType });

            if (rows.Count == 0)
                return null;

            var row = rows[0];
            return $"نوع العين اليمنى ({row.Right}) من شركة {row.RightCompany}، ونوع العين اليسرى ({row.Left}) من شركة {row.LeftCompany} — يجب أن يكون النوعان من الشركة نفسها";
        });
    }
}
