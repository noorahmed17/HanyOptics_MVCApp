using System.ComponentModel.DataAnnotations;
using HanyOptics.Domain.Enums;

namespace HanyOptics.BusinessLogic.Models;

public class NewOrderCustomerRequest : IValidatableObject
{
    // A registered customer is identified by phone alone (required unless IsWalkIn). A
    // customer who leaves no number is a walk-in, whatever name they give: that name goes
    // on the invoice only (CustomerNameOnInvoice) and never creates a customer row.
    [Display(Name = "رقم الهاتف")]
    public string? Phone { get; set; }

    // Pre-filled from the phone lookup if the customer already exists; otherwise
    // whatever the user types is used to create a new customer (optional either way).
    // Ignored for a walk-in - the service substitutes the standing identity.
    // 100 = the width of customers.name; a longer name would fail at the final save.
    [StringLength(100, ErrorMessage = "اسم العميل المسجَّل لا يزيد على 100 حرف")]
    [Display(Name = "اسم العميل المسجَّل")]
    public string? CustomerName { get; set; }

    // The name printed on this invoice (orders.customer_name). In phone mode it starts out
    // as CustomerName and can then be changed freely (the glasses may be for someone else);
    // for a walk-in it is the only name there is. Blank is saved as null, and the service
    // then falls back to the customer's own name - "زبون عابر" for a walk-in.
    // 100 = the width of orders.customer_name; a longer name would be cut silently.
    [StringLength(100, ErrorMessage = "اسم العميل على الفاتورة لا يزيد على 100 حرف")]
    [Display(Name = "اسم العميل على الفاتورة")]
    public string? CustomerNameOnInvoice { get; set; }

    // A one-off customer with no phone number. The service substitutes the standing
    // placeholder identity (WalkInPhone/WalkInName) so these orders all collapse onto a
    // single "زبون عابر" customer row instead of littering the table.
    //
    // Which customer type step 1 opens on. true = «زبون عابر», false = «عميل برقم هاتف».
    // This is the only line to change to switch the default.
    [Display(Name = "زبون عابر")]
    public bool IsWalkIn { get; set; } = true;

    [Required(ErrorMessage = "رقم الفاتورة مطلوب")]
    // 50 = the width of orders.invoice_number.
    [StringLength(50, ErrorMessage = "رقم الفاتورة لا يزيد على 50 حرفًا")]
    [Display(Name = "رقم الفاتورة")]
    public string InvoiceNumber { get; set; } = string.Empty;

    [Display(Name = "نوع التسليم")]
    public DeliveryType DeliveryType { get; set; } = DeliveryType.Normal;

    [Display(Name = "الطبيب المُحوِّل")]
    public int? DoctorId { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsWalkIn && string.IsNullOrWhiteSpace(Phone))
            yield return new ValidationResult(WalkInCustomer.MissingPhoneMessage, new[] { nameof(Phone) });

        if (!IsWalkIn && !string.IsNullOrWhiteSpace(Phone))
        {
            var normalized = EgyptianMobile.Normalize(Phone);
            if (normalized is null)
                yield return new ValidationResult(EgyptianMobile.InvalidMessage, new[] { nameof(Phone) });
            // The walk-in number is reserved: a registered customer on it would be the shared
            // walk-in row itself, and its name could then be changed from this form.
            else if (WalkInCustomer.IsWalkInPhone(normalized))
                yield return new ValidationResult(WalkInCustomer.ReservedPhoneMessage, new[] { nameof(Phone) });
        }
    }
}
