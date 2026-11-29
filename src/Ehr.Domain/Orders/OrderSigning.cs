using Ehr.Data.Orders;
using Ehr.Domain.Phi;

namespace Ehr.Domain.Orders;

// UC 1 Place an order (Tahseen Arnan): the rules "Sign order" holds an order to once its item is checked
// (ClinicalOrders.CheckAsync) and the form read (PhiReader.OrderFormAsync), whichever client sent it: the web's order form
// (Ehr.Web's Areas/Clinical/Pages/Patients/Orders/New) and the desktop's orders API both call these, so neither decides
// them alone. A duplicate needs a reason; a warning that stops the order (OrderSafetyText.NeedsReason) needs an override
// reason; every reason is at most OrderForms.MaximumReasonLength once trimmed; a refill is approved only by the item that
// renews its medication; and warnings that don't stop the order are shown once before it is signed. The database checks
// the duplicate and the warnings again when it signs (60-orders.sql); when it finds one the form hadn't, the form asks
// for the reason with AfterRefusal's words.
public static class OrderSigning
{
    public const string DuplicateReasonRequired = "Reason for duplicate order is required.";

    public const string OverrideReasonRequired = "Override reason is required.";

    public static readonly string ReasonTooLong = $"Reason must be {OrderForms.MaximumReasonLength} characters or less.";

    // What else is wrong with the order, added to the item's and details' errors by field: "DuplicateReason",
    // "SafetyReason", "ChangeReason" or "Item".
    public static void Check(OrderForm form, OrderEntry entry, Dictionary<string, string> errors)
    {
        var reason = Trimmed(entry.DuplicateReason);
        if (form.Duplicates.Count > 0 && reason is null)
        {
            errors["DuplicateReason"] = DuplicateReasonRequired;
        }
        else if (reason?.Length > OrderForms.MaximumReasonLength)
        {
            errors["DuplicateReason"] = ReasonTooLong;
        }

        // Step 8: what the database knows against this order was read with the form. Signing needs a reason then.
        var safetyReason = Trimmed(entry.SafetyReason);
        if (Stops(form) && safetyReason is null)
        {
            errors["SafetyReason"] = OverrideReasonRequired;
        }
        else if (safetyReason?.Length > OrderForms.MaximumReasonLength)
        {
            errors["SafetyReason"] = ReasonTooLong;
        }

        if (Trimmed(entry.ChangeReason)?.Length > OrderForms.MaximumReasonLength)
        {
            errors["ChangeReason"] = ReasonTooLong;
        }

        if (form.Refill is { } asked && !form.RenewsRefill)
        {
            errors["Item"] = $"Item must be {asked.CatalogItem} for this refill.";
        }
    }

    // Whether a warning stops the order until a reason is given.
    public static bool Stops(OrderForm form) => form.Warnings.Any(OrderSafetyText.NeedsReason);

    // Nothing to fix, but warnings that don't stop the order that haven't been shown yet: the form shows them first,
    // and the next "Sign order" signs.
    public static bool ShowsNotesFirst(OrderForm form, OrderEntry entry) => form.Warnings.Count > 0 && !Stops(form) && !entry.SafetySeen;

    // Signs the checked order with what the form found: a duplicate reason only for a duplicate, an override reason only
    // for a warning that stops it, a change's reason, and the refill request or dictation proposal it answers.
    public static Task<(Order? Order, SignRefusal? Refusal)> SignAsync(
        ClinicalOrders orders, Guid patient, OrderCatalogItem item, OrderForm form, OrderEntry entry, Guid? replaces, Guid? refill, Guid? proposal,
        CancellationToken cancellationToken) =>
        orders.SignAsync(patient, item, OrderForms.Details(entry.Type, entry.Details), form.Duplicates.Count > 0 ? Trimmed(entry.DuplicateReason) : null,
            cancellationToken, replaces, Trimmed(entry.ChangeReason), Stops(form) ? Trimmed(entry.SafetyReason) : null, refill, proposal);

    // What the form asks for when the database refused the order for something the form hadn't found: a warning that
    // appeared since (Unsafe), or another order for the same item signed at the same moment (Duplicate).
    public static Dictionary<string, string> AfterRefusal(SignRefusal refusal) => refusal == SignRefusal.Unsafe
        ? new() { ["SafetyReason"] = OverrideReasonRequired }
        : new() { ["DuplicateReason"] = DuplicateReasonRequired };

    static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

// What the clinician entered on the order form: the type, the item as typed or picked, the type's details by name, the
// reasons the form may ask for, and whether the warnings that don't stop the order have been shown.
public sealed record OrderEntry(
    string Type, string? Item, IReadOnlyDictionary<string, string?> Details, string? DuplicateReason, string? SafetyReason, bool SafetySeen,
    string? ChangeReason);
