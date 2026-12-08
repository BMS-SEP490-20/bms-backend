using System.Text.Json.Serialization;

namespace BMS.Application.DTOs.Billing;

public sealed class SePayWebhookPayload
{
    public long Id { get; set; }
    public string? Gateway { get; set; }
    public string? AccountNumber { get; set; }
    public string? Code { get; set; }
    public string? Content { get; set; }
    public string? TransferType { get; set; }
    public decimal TransferAmount { get; set; }
    public string? ReferenceCode { get; set; }
}

public sealed class SePayCheckoutDto
{
    public string AppointmentId { get; set; } = string.Empty;
    public string AppointmentCode { get; set; } = string.Empty;
    public string? OrderId { get; set; }
    public string? OrderNumber { get; set; }
    public bool IsAdditionalOrder { get; set; }
    public string PackageName { get; set; } = string.Empty;
    public string VisitDate { get; set; } = string.Empty;
    public string SlotTime { get; set; } = string.Empty;
    public string DoctorName { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string? TransactionId { get; set; }
    public string? PaidAt { get; set; }
    public string Status { get; set; } = string.Empty;
    public bool Paid { get; set; }
    public decimal Amount { get; set; }
    public string TransferContent { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public string BankCode { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public string QrUrl { get; set; } = string.Empty;
    public bool AllowSandbox { get; set; }
}

public sealed class PendingAdditionalOrderItemDto
{
    public string TestCode { get; set; } = string.Empty;
    public string TestName { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public sealed class PendingAdditionalOrderDto
{
    public string OrderId { get; set; } = string.Empty;
    public string OrderNumber { get; set; } = string.Empty;
    public string? AppointmentId { get; set; }
    public string? AppointmentCode { get; set; }
    public string? InvoiceId { get; set; }
    public string? InvoiceCode { get; set; }
    public string DoctorName { get; set; } = string.Empty;
    public string ClinicalIndication { get; set; } = string.Empty;
    public string Priority { get; set; } = "Routine";
    public string Status { get; set; } = string.Empty;
    public bool Paid { get; set; }
    public bool IsAdditional { get; set; }
    public decimal Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public List<PendingAdditionalOrderItemDto> Items { get; set; } = new();
    public SePayCheckoutDto? Checkout { get; set; }
}
