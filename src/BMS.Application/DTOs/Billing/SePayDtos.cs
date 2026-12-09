using System.Text.Json.Serialization;

namespace BMS.Application.DTOs.Billing;

/// <summary>
/// Incoming bank-transfer notification payload posted by SePay webhook to reconcile unpaid appointments or add-on orders.
/// </summary>
public sealed class SePayWebhookPayload
{
    /// <summary>Unique SePay transaction event identifier used for idempotent webhook processing.</summary>
    public long Id { get; set; }

    /// <summary>Bank gateway name reported by SePay.</summary>
    public string? Gateway { get; set; }

    /// <summary>Receiving clinic bank account number verified against configured <c>SePayOptions.AccountNumber</c>.</summary>
    public string? AccountNumber { get; set; }

    /// <summary>Parsed payment code extracted by SePay when present.</summary>
    public string? Code { get; set; }

    /// <summary>Raw bank transfer remark containing the deterministic BMS transfer reference.</summary>
    public string? Content { get; set; }

    /// <summary>Direction of transfer; only inbound (<c>in</c>) transfers are eligible for settlement.</summary>
    public string? TransferType { get; set; }

    /// <summary>Exact VND amount transferred by the payer; must cover the billed total.</summary>
    public decimal TransferAmount { get; set; }

    /// <summary>Bank-assigned transaction reference code persisted on the settled invoice/receipt.</summary>
    public string? ReferenceCode { get; set; }
}

/// <summary>
/// Checkout state and VietQR payment instructions returned to Web and Mobile clients for an appointment or supplementary order.
/// </summary>
public sealed class SePayCheckoutDto
{
    /// <summary>Linked appointment document identifier.</summary>
    public string AppointmentId { get; set; } = string.Empty;

    /// <summary>Human-readable appointment code (e.g., <c>APT-261209-0001</c>).</summary>
    public string AppointmentCode { get; set; } = string.Empty;

    /// <summary>Optional supplementary test order ID when paying for doctor-added tests after initial check-in.</summary>
    public string? OrderId { get; set; }

    /// <summary>Human-readable supplementary order code (e.g., <c>ORD-...</c>).</summary>
    public string? OrderNumber { get; set; }

    /// <summary>Indicates whether this checkout settles a supplementary test order rather than the initial appointment.</summary>
    public bool IsAdditionalOrder { get; set; }

    /// <summary>Display name of the booked test package or supplementary test bundle.</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>Scheduled visit date formatted for patient display.</summary>
    public string VisitDate { get; set; } = string.Empty;

    /// <summary>Scheduled 30-minute time slot window.</summary>
    public string SlotTime { get; set; } = string.Empty;

    /// <summary>Assigned physician display name.</summary>
    public string DoctorName { get; set; } = string.Empty;

    /// <summary>Assigned consultation or phlebotomy room name.</summary>
    public string RoomName { get; set; } = string.Empty;

    /// <summary>Settled bank or sandbox transaction reference once payment completes.</summary>
    public string? TransactionId { get; set; }

    /// <summary>ISO timestamp of confirmed settlement, or <c>null</c> while pending.</summary>
    public string? PaidAt { get; set; }

    /// <summary>Current payment/appointment workflow status (e.g., <c>PendingPayment</c>, <c>Paid</c>, <c>Confirmed</c>).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary><c>true</c> once settlement is confirmed and the pre-collection payment gate is cleared.</summary>
    public bool Paid { get; set; }

    /// <summary>Exact amount due in VND.</summary>
    public decimal Amount { get; set; }

    /// <summary>Deterministic transfer remark the patient must include so SePay webhook auto-matches the invoice.</summary>
    public string TransferContent { get; set; } = string.Empty;

    /// <summary>Clinic beneficiary bank account number.</summary>
    public string AccountNumber { get; set; } = string.Empty;

    /// <summary>Clinic beneficiary bank code.</summary>
    public string BankCode { get; set; } = string.Empty;

    /// <summary>Clinic beneficiary account holder name.</summary>
    public string AccountName { get; set; } = string.Empty;

    /// <summary>Pre-built VietQR image URL encoding bank, account, amount, and transfer remark.</summary>
    public string QrUrl { get; set; } = string.Empty;

    /// <summary>Exposes whether the client may render the Development-only sandbox payment shortcut.</summary>
    public bool AllowSandbox { get; set; }
}

/// <summary>
/// Line-item representation of an individual test inside a doctor-ordered supplementary test bundle.
/// </summary>
public sealed class PendingAdditionalOrderItemDto
{
    /// <summary>Catalog code of the added test or package.</summary>
    public string TestCode { get; set; } = string.Empty;

    /// <summary>Display name of the added test or package.</summary>
    public string TestName { get; set; } = string.Empty;

    /// <summary>Snapshot unit price in VND at the time the doctor created the supplementary order.</summary>
    public decimal Price { get; set; }
}

/// <summary>
/// Summary of a supplementary test order created by a doctor that requires separate payment settlement
/// before laboratory specimen collection (BR-064 / Option A workflow).
/// </summary>
public sealed class PendingAdditionalOrderDto
{
    /// <summary>Supplementary test order document ID.</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>Human-readable order code.</summary>
    public string OrderNumber { get; set; } = string.Empty;

    /// <summary>Parent appointment document ID linked to this visit.</summary>
    public string? AppointmentId { get; set; }

    /// <summary>Parent appointment code.</summary>
    public string? AppointmentCode { get; set; }

    /// <summary>Generated draft/unpaid supplementary invoice ID.</summary>
    public string? InvoiceId { get; set; }

    /// <summary>Human-readable invoice code.</summary>
    public string? InvoiceCode { get; set; }

    /// <summary>Ordering physician display name.</summary>
    public string DoctorName { get; set; } = string.Empty;

    /// <summary>Clinical indication note recorded by the physician.</summary>
    public string ClinicalIndication { get; set; } = string.Empty;

    /// <summary>Order urgency classification (<c>Routine</c>, <c>Urgent</c>, or <c>STAT</c>).</summary>
    public string Priority { get; set; } = "Routine";

    /// <summary>Current order lifecycle state.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary><c>true</c> if the supplementary invoice has been settled.</summary>
    public bool Paid { get; set; }

    /// <summary>Always <c>true</c> for supplementary orders separated from the base appointment invoice.</summary>
    public bool IsAdditional { get; set; }

    /// <summary>Total supplementary fee in VND.</summary>
    public decimal Amount { get; set; }

    /// <summary>UTC timestamp when the doctor issued the supplementary order.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>UTC timestamp when payment was confirmed, if settled.</summary>
    public DateTime? PaidAt { get; set; }

    /// <summary>Individual tests included in the supplementary order.</summary>
    public List<PendingAdditionalOrderItemDto> Items { get; set; } = new();

    /// <summary>Embedded SePay VietQR checkout instructions for immediate patient settlement.</summary>
    public SePayCheckoutDto? Checkout { get; set; }
}
