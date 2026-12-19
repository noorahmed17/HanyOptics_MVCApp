namespace HanyOptics.BusinessLogic.Models;

// The standing placeholder identity for a one-off customer who left no phone number (any
// name they gave goes on the invoice only). Because `customers.phone` is indexed but NOT unique, and the wizard
// resolves customers by phone, every walk-in order naturally collapses onto this single
// customer row instead of creating a near-duplicate for each visit.
public static class WalkInCustomer
{
    // 01 followed by zeros - an obviously-not-real Egyptian mobile number, and the same
    // 11-digit shape as a genuine one so it never breaks phone formatting or the input's
    // maxlength.
    public const string Phone = "01000000000";

    public const string Name = "زبون عابر";

    // Shown when step 1 is submitted in phone mode without a phone number: a registered
    // customer is identified by phone alone, so no number means choosing «زبون عابر».
    public const string MissingPhoneMessage = "أدخل رقم الهاتف — أو اختر «زبون عابر»";

    // Refused wherever a real customer's number is entered (new customer, step 1): the number belongs to the shared walk-in row, which must never be renamed or reused as
    // a registered customer. Written once so every place says the same thing.
    public const string ReservedPhoneMessage = "هذا الرقم مخصص لـ«زبون عابر». أدخل رقم العميل الحقيقي.";

    public static bool IsWalkInPhone(string? phone) =>
        string.Equals(phone?.Trim(), Phone, StringComparison.Ordinal);
}
