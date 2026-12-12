namespace HanyOptics.BusinessLogic.Models;

// The same limits sp_set_item_prescription enforces, checked here first so the user gets
// the message next to the field instead of after a round trip to the database. The stored
// procedure stays the real guard - a rule changed in one place must be changed in both.
//
// The + / - sign rule (a non-zero SPH or CYL must be typed with its sign) lives in the form
// script only: once the text is a decimal the sign of a positive number is gone, so there is
// nothing left here to check.
public static class PrescriptionRules
{
    public const string UnreadableNumberMessage = "القيمة المكتوبة غير مفهومة — اكتب رقمًا فقط";

    private const string SphereMessage = "يجب أن يكون الكروي (SPH) بين -30 و+30 ومن مضاعفات 0.25";
    private const string CylinderMessage = "يجب أن يكون الأسطواني (CYL) بين -10 و+10 ومن مضاعفات 0.25";
    private const string AxisMessage = "يجب أن يكون المحور (AXIS) بين 0 و180";
    private const string AxisMissingMessage = "يوجد أسطواني بلا محور — اكتب المحور";
    private const string AddMessage = "يجب أن تكون الإضافة (ADD) بين 0.25 و4.00 ومن مضاعفات 0.25";
    private const string PdMessage = "يجب أن يكون PD بين 40 و80 ومن مضاعفات 0.5";

    // Field name -> message, empty when everything is fine. Names are the property names,
    // the same ones the form fields post under, so ModelState can show each next to its box.
    public static Dictionary<string, string> Validate(PrescriptionInput rx)
    {
        var errors = new Dictionary<string, string>();

        CheckSphere(errors, nameof(rx.RightSphere), rx.RightSphere);
        CheckSphere(errors, nameof(rx.LeftSphere), rx.LeftSphere);
        CheckSphere(errors, nameof(rx.RightNearSphere), rx.RightNearSphere);
        CheckSphere(errors, nameof(rx.LeftNearSphere), rx.LeftNearSphere);

        CheckEye(errors, nameof(rx.RightCylinder), rx.RightCylinder, nameof(rx.RightAxis), rx.RightAxis);
        CheckEye(errors, nameof(rx.LeftCylinder), rx.LeftCylinder, nameof(rx.LeftAxis), rx.LeftAxis);
        CheckEye(errors, nameof(rx.RightNearCylinder), rx.RightNearCylinder, nameof(rx.RightNearAxis), rx.RightNearAxis);
        CheckEye(errors, nameof(rx.LeftNearCylinder), rx.LeftNearCylinder, nameof(rx.LeftNearAxis), rx.LeftNearAxis);

        if (rx.AddPower is { } add && (add < 0.25m || add > 4m || !IsMultipleOf(add, 4)))
            errors[nameof(rx.AddPower)] = AddMessage;

        CheckPd(errors, nameof(rx.Pd), rx.Pd);
        CheckPd(errors, nameof(rx.NearPd), rx.NearPd);

        return errors;
    }

    private static void CheckSphere(Dictionary<string, string> errors, string field, decimal? value)
    {
        if (value is { } v && (v < -30m || v > 30m || !IsMultipleOf(v, 4)))
            errors[field] = SphereMessage;
    }

    private static void CheckEye(Dictionary<string, string> errors, string cylinderField, decimal? cylinder, string axisField, int? axis)
    {
        if (cylinder is { } c && (c < -10m || c > 10m || !IsMultipleOf(c, 4)))
            errors[cylinderField] = CylinderMessage;

        if (axis is { } a && (a < 0 || a > 180))
            errors[axisField] = AxisMessage;
        else if (axis is null && (cylinder ?? 0m) != 0m && !errors.ContainsKey(cylinderField))
            errors[axisField] = AxisMissingMessage;
    }

    private static void CheckPd(Dictionary<string, string> errors, string field, decimal? value)
    {
        if (value is { } v && (v < 40m || v > 80m || !IsMultipleOf(v, 2)))
            errors[field] = PdMessage;
    }

    // value is a whole number of 1/steps (steps 4 = quarters, 2 = halves).
    private static bool IsMultipleOf(decimal value, int stepsPerUnit)
    {
        var scaled = value * stepsPerUnit;
        return scaled == decimal.Truncate(scaled);
    }
}
