using System.Globalization;
using System.Text.RegularExpressions;
using BMS.Application.DTOs.Billing;
using BMS.Application.DTOs.Notifications;
using BMS.Application.Interfaces;
using BMS.Application.Options;
using BMS.Core;
using BMS.Core.Constants;
using BMS.Core.Entities;
using BMS.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BMS.Application.Services;

/// <summary>
/// Application service orchestrating SePay VietQR bank-transfer checkout, sandbox simulation,
/// and incoming webhook reconciliation for appointments and doctor-prescribed additional test orders
/// (UC24, UC37, UC87).
/// </summary>
/// <remarks>
/// Matches incoming bank transfers by embedded payment codes (<c>APT...</c> or <c>ORD...</c>),
/// validates minimum transfer amounts, updates appointment/order and invoice records atomically,
/// and dispatches confirmation notifications.
/// </remarks>
public sealed class SePayPaymentService(
    IAppointmentRepository appointments,
    ITestPackageRepository packages,
    IPatientOwnership ownership,
    IInvoiceRepository invoices,
    IOptions<SePayOptions> options,
    ILogger<SePayPaymentService> logger,
    ITestOrderRepository? orders = null,
    IPatientRepository? patients = null,
    INotificationService? notifications = null)
{
    private static readonly Regex AppointmentCodePattern = new(@"APT-?\d{6}-?\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OrderCodePattern = new(@"ORD-?\d{8}-?\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Gets a value indicating whether the server has both a bank account number and bank code configured for VietQR generation.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(options.Value.AccountNumber) &&
        !string.IsNullOrWhiteSpace(options.Value.BankCode);

    /// <summary>
    /// Determines whether the caller is permitted to trigger demo/sandbox payment simulation.
    /// </summary>
    /// <param name="isPatient">
    /// <see langword="true"/> if the authenticated user holds only the Patient role; staff roles may always simulate.
    /// </param>
    /// <returns><see langword="true"/> for staff roles, or for patients when <see cref="SePayOptions.EnableSandbox"/> is enabled.</returns>
    public bool CanSimulate(bool isPatient) => !isPatient || options.Value.EnableSandbox;

    /// <summary>
    /// Validates the incoming SePay webhook <c>Authorization</c> header against <see cref="SePayOptions.WebhookApiKey"/>.
    /// </summary>
    /// <param name="authorizationHeader">Raw <c>Authorization</c> header value (supports <c>Apikey &lt;key&gt;</c> or <c>Bearer &lt;key&gt;</c>).</param>
    /// <returns><see langword="true"/> when no webhook key is configured or the provided token matches exactly.</returns>
    public bool ApiKeyMatches(string? authorizationHeader)
    {
        var expected = options.Value.WebhookApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(expected)) return true;
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return false;

        var provided = authorizationHeader.Trim();
        const string prefix = "Apikey ";
        if (provided.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            provided = provided[prefix.Length..].Trim();
        else if (provided.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            provided = provided["Bearer ".Length..].Trim();

        return string.Equals(provided, expected, StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds VietQR checkout details and current settlement state for a booked appointment.
    /// </summary>
    /// <param name="appointmentId">Appointment MongoDB ID or human-readable appointment code.</param>
    /// <param name="currentUserId">Authenticated user identifier used for patient ownership verification.</param>
    /// <param name="isPatient">Indicates whether patient-level ownership isolation must be enforced.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The populated <see cref="SePayCheckoutDto"/>, or <see langword="null"/> if not found or unauthorized.</returns>
    public async Task<SePayCheckoutDto?> GetCheckoutAsync(string appointmentId, string? currentUserId, bool isPatient, CancellationToken ct)
    {
        var appointment = await FindAppointmentAsync(appointmentId, ct);
        if (appointment == null) return null;
        if (isPatient && !string.IsNullOrWhiteSpace(currentUserId))
        {
            var isOwn = string.Equals(appointment.PatientId, currentUserId, StringComparison.Ordinal)
                || await ownership.IsOwnPatientAsync(currentUserId, appointment.PatientId, ct);
            if (!isOwn) return null;
        }

        var amount = await ResolveAmountAsync(appointment, ct);
        var content = BuildPaymentCode(appointment.AppointmentCode);
        var account = options.Value.AccountNumber?.Trim() ?? string.Empty;
        var bank = options.Value.BankCode?.Trim() ?? string.Empty;
        var package = string.IsNullOrWhiteSpace(appointment.PackageId)
            ? null
            : await packages.GetByIdOrCodeAsync(appointment.PackageId, includeInactive: true, ct);
        var doctor = string.IsNullOrWhiteSpace(appointment.DoctorId)
            ? null
            : await appointments.GetDoctorAsync(appointment.DoctorId, ct);
        var duty = await FindDutyShiftAsync(appointment, ct);
        var qr = string.Empty;
        if (IsConfigured && amount > 0)
        {
            qr = "https://qr.sepay.vn/img?acc=" + Uri.EscapeDataString(account)
                + "&bank=" + Uri.EscapeDataString(bank)
                + "&amount=" + amount.ToString("0", CultureInfo.InvariantCulture)
                + "&des=" + Uri.EscapeDataString(content);
        }

        return new SePayCheckoutDto
        {
            AppointmentId = appointment.Id,
            AppointmentCode = appointment.AppointmentCode,
            PackageName = package?.PackageName ?? string.Empty,
            VisitDate = ClinicClock.CalendarDate(appointment.AppointmentDate).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            SlotTime = appointment.StartTime.ToString(@"hh\:mm"),
            DoctorName = FirstText(doctor?.FullName, duty?.EmployeeName),
            RoomName = FirstText(duty?.RoomName, appointment.RoomId),
            TransactionId = appointment.SepayTransactionId,
            PaidAt = appointment.PaidAt?.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
            Status = appointment.Status.ToString(),
            Paid = appointment.Status == AppointmentStatus.Confirmed || appointment.PaidAt != null,
            Amount = appointment.PaidAmount ?? amount,
            TransferContent = content,
            AccountNumber = account,
            BankCode = bank,
            AccountName = options.Value.AccountName?.Trim() ?? string.Empty,
            QrUrl = qr,
            AllowSandbox = CanSimulate(isPatient)
        };
    }

    /// <summary>
    /// Simulates a successful SePay transfer for an appointment and marks its linked unpaid invoice as paid.
    /// </summary>
    /// <param name="appointmentId">Target appointment ID or appointment code.</param>
    /// <param name="currentUserId">Authenticated user identifier.</param>
    /// <param name="isPatient">Indicates whether patient ownership and sandbox permissions apply.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the appointment transitioned to confirmed; otherwise <see langword="false"/>.</returns>
    public async Task<bool> SimulatePaymentSuccessAsync(string appointmentId, string? currentUserId, bool isPatient, CancellationToken ct)
    {
        if (!CanSimulate(isPatient)) return false;
        var appointment = await FindAppointmentAsync(appointmentId, ct);
        if (appointment == null) return false;
        if (isPatient && !string.IsNullOrWhiteSpace(currentUserId))
        {
            var isOwn = string.Equals(appointment.PatientId, currentUserId, StringComparison.Ordinal)
                || await ownership.IsOwnPatientAsync(currentUserId, appointment.PatientId, ct);
            if (!isOwn) return false;
        }

        var amount = await ResolveAmountAsync(appointment, ct);
        var demoTxId = $"DEMO-{DateTime.UtcNow:yyyyMMddHHmmss}-{Random.Shared.Next(1000, 9999)}";
        var confirmed = await appointments.TryConfirmPaymentAsync(appointment.Id, demoTxId, amount, ct);
        if (confirmed)
        {
            logger.LogInformation("Appointment {Code} confirmed via Demo simulation.", appointment.AppointmentCode);
            try
            {
                var invoiceList = await invoices.GetInvoicesAsync(appointment.PatientId, InvoiceStatus.Unpaid, null, null, 1, 50, ct);
                var linkedInvoice = invoiceList.FirstOrDefault(i =>
                    string.IsNullOrWhiteSpace(i.OrderId) &&
                    (i.AppointmentId == appointment.Id || i.AppointmentId == appointment.AppointmentCode));
                if (linkedInvoice != null)
                {
                    linkedInvoice.Status = InvoiceStatus.Paid;
                    linkedInvoice.PaidAt = DateTime.UtcNow;
                    linkedInvoice.PaymentMethod = PaymentMethod.BankingQR;
                    linkedInvoice.TransactionReference = demoTxId;
                    linkedInvoice.ReceiptNumber = $"REC-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpper()}";
                    await invoices.UpdateAsync(linkedInvoice, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to update linked invoice for appointment {AppointmentId}", appointment.Id);
            }
        }
        return confirmed;
    }

    /// <summary>
    /// Processes an incoming SePay bank-transfer webhook notification idempotently.
    /// </summary>
    /// <remarks>
    /// Ignores outgoing transfers (<c>TransferType != "in"</c>), attempts to match an additional
    /// test order first and then an appointment, verifies that the received amount covers the expected total,
    /// and reconciles the corresponding invoice record.
    /// </remarks>
    /// <param name="payload">Webhook payload delivered by SePay.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task HandleWebhookAsync(SePayWebhookPayload payload, CancellationToken ct)
    {
        if (!string.Equals(payload.TransferType, "in", StringComparison.OrdinalIgnoreCase))
            return;

        var matchedOrder = await MatchOrderAsync(payload, ct);
        if (matchedOrder != null)
        {
            if (IsOrderPaid(matchedOrder))
                return;

            if (matchedOrder.TotalAmount <= 0 || payload.TransferAmount + 0.01m < matchedOrder.TotalAmount)
            {
                logger.LogWarning(
                    "SePay transfer {TransactionId} for order {OrderNumber} amount {Paid} is below expected {Expected}.",
                    payload.Id, matchedOrder.OrderNumber, payload.TransferAmount, matchedOrder.TotalAmount);
                return;
            }

            var orderTxRef = payload.Id.ToString(CultureInfo.InvariantCulture);
            await SettleOrderPaymentAsync(matchedOrder, orderTxRef, payload.TransferAmount, "SEPAY-WEBHOOK", ct);
            return;
        }

        var appointment = await MatchAppointmentAsync(payload, ct);
        if (appointment == null)
        {
            logger.LogInformation("SePay transfer {TransactionId} did not match an appointment.", payload.Id);
            return;
        }

        if (appointment.Status == AppointmentStatus.Confirmed)
            return;

        var expected = await ResolveAmountAsync(appointment, ct);
        if (expected <= 0 || payload.TransferAmount + 0.01m < expected)
        {
            logger.LogWarning(
                "SePay transfer {TransactionId} for {Code} amount {Paid} is below expected {Expected}.",
                payload.Id, appointment.AppointmentCode, payload.TransferAmount, expected);
            return;
        }

        var txRef = payload.Id.ToString(CultureInfo.InvariantCulture);
        var confirmed = await appointments.TryConfirmPaymentAsync(
            appointment.Id,
            txRef,
            payload.TransferAmount,
            ct);
        if (confirmed)
        {
            logger.LogInformation(
                "Appointment {Code} confirmed from SePay transaction {TransactionId}.",
                appointment.AppointmentCode, payload.Id);
            try
            {
                var invoiceList = await invoices.GetInvoicesAsync(appointment.PatientId, null, null, null, 1, 50, ct);
                var linkedInvoice = invoiceList.FirstOrDefault(i =>
                    string.IsNullOrWhiteSpace(i.OrderId) &&
                    (i.AppointmentId == appointment.Id ||
                     i.AppointmentId == appointment.AppointmentCode ||
                     i.AppointmentCode == appointment.AppointmentCode));
                if (linkedInvoice != null)
                {
                    linkedInvoice.Status = InvoiceStatus.Paid;
                    linkedInvoice.PaidAt = DateTime.UtcNow;
                    linkedInvoice.PaymentMethod = PaymentMethod.BankingQR;
                    linkedInvoice.TransactionReference = txRef;
                    if (payload.TransferAmount > 0)
                    {
                        linkedInvoice.TotalAmount = payload.TransferAmount;
                        if (linkedInvoice.SubTotal <= 0) linkedInvoice.SubTotal = payload.TransferAmount;
                    }
                    linkedInvoice.ReceiptNumber ??= $"REC-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpper()}";
                    await invoices.UpdateAsync(linkedInvoice, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to update linked invoice on SePay webhook for appointment {AppointmentId}", appointment.Id);
            }
        }
    }

    /// <summary>
    /// Builds VietQR checkout details for a doctor-ordered additional test order.
    /// </summary>
    /// <param name="orderId">Test order identifier or order number.</param>
    /// <param name="currentUserId">Authenticated user identifier for patient ownership checks.</param>
    /// <param name="isPatient">Indicates whether patient-level ownership isolation applies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The populated <see cref="SePayCheckoutDto"/>, or <see langword="null"/> if not found, cancelled, or unauthorized.</returns>
    public async Task<SePayCheckoutDto?> GetOrderCheckoutAsync(string orderId, string? currentUserId, bool isPatient, CancellationToken ct)
    {
        if (orders == null || string.IsNullOrWhiteSpace(orderId)) return null;
        var order = await FindOrderAsync(orderId.Trim(), ct);
        if (order == null || order.Status == TestOrderStatus.Cancelled) return null;

        if (isPatient && !string.IsNullOrWhiteSpace(currentUserId))
        {
            var isOwn = string.Equals(order.PatientId, currentUserId, StringComparison.Ordinal)
                || await ownership.IsOwnPatientAsync(currentUserId, order.PatientId, ct);
            if (!isOwn) return null;
        }

        var invoice = await invoices.GetByOrderIdAsync(order.Id, ct);
        Appointment? linkedApt = null;
        if (!string.IsNullOrWhiteSpace(order.AppointmentId))
        {
            linkedApt = await FindAppointmentAsync(order.AppointmentId, ct);
        }

        var amount = order.TotalAmount > 0 ? order.TotalAmount : (invoice?.TotalAmount ?? 0m);
        var content = BuildOrderPaymentCode(order.OrderNumber);
        var account = options.Value.AccountNumber?.Trim() ?? string.Empty;
        var bank = options.Value.BankCode?.Trim() ?? string.Empty;
        var qr = string.Empty;
        if (IsConfigured && amount > 0)
        {
            qr = "https://qr.sepay.vn/img?acc=" + Uri.EscapeDataString(account)
                + "&bank=" + Uri.EscapeDataString(bank)
                + "&amount=" + amount.ToString("0", CultureInfo.InvariantCulture)
                + "&des=" + Uri.EscapeDataString(content);
        }

        var pkgSummary = order.Items != null && order.Items.Count > 0
            ? string.Join(", ", order.Items.Select(i => !string.IsNullOrWhiteSpace(i.TestName) ? i.TestName : i.TestCode).Distinct())
            : "Xét nghiệm chỉ định bổ sung";

        var paid = IsOrderPaid(order) || invoice?.Status == InvoiceStatus.Paid;
        return new SePayCheckoutDto
        {
            AppointmentId = linkedApt?.Id ?? order.AppointmentId ?? order.Id,
            AppointmentCode = linkedApt?.AppointmentCode ?? order.AppointmentId ?? order.OrderNumber,
            OrderId = order.Id,
            OrderNumber = order.OrderNumber,
            IsAdditionalOrder = order.IsAdditional,
            PackageName = pkgSummary,
            VisitDate = ClinicClock.CalendarDate(order.ScheduledDate).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            SlotTime = order.CreatedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
            DoctorName = order.DoctorName,
            RoomName = linkedApt?.RoomId ?? "Phòng khám lâm sàng",
            TransactionId = invoice?.TransactionReference ?? invoice?.ReceiptNumber,
            PaidAt = (order.PaidAt ?? invoice?.PaidAt)?.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
            Status = order.Status.ToString(),
            Paid = paid,
            Amount = amount,
            TransferContent = content,
            AccountNumber = account,
            BankCode = bank,
            AccountName = options.Value.AccountName?.Trim() ?? string.Empty,
            QrUrl = qr,
            AllowSandbox = CanSimulate(isPatient)
        };
    }

    /// <summary>
    /// Simulates SePay payment settlement for an additional test order and releases it to the laboratory queue.
    /// </summary>
    /// <param name="orderId">Additional test order identifier or order number.</param>
    /// <param name="currentUserId">Authenticated user identifier.</param>
    /// <param name="isPatient">Indicates whether patient ownership and sandbox restrictions apply.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if the order is now settled (including idempotent repeats); otherwise <see langword="false"/>.</returns>
    public async Task<bool> SimulateOrderPaymentSuccessAsync(string orderId, string? currentUserId, bool isPatient, CancellationToken ct)
    {
        if (!CanSimulate(isPatient) || orders == null || string.IsNullOrWhiteSpace(orderId)) return false;
        var order = await FindOrderAsync(orderId.Trim(), ct);
        if (order == null || order.Status == TestOrderStatus.Cancelled) return false;

        if (isPatient && !string.IsNullOrWhiteSpace(currentUserId))
        {
            var isOwn = string.Equals(order.PatientId, currentUserId, StringComparison.Ordinal)
                || await ownership.IsOwnPatientAsync(currentUserId, order.PatientId, ct);
            if (!isOwn) return false;
        }

        if (IsOrderPaid(order)) return true;

        var demoTxId = $"DEMO-ORD-{DateTime.UtcNow:yyyyMMddHHmmss}-{Random.Shared.Next(1000, 9999)}";
        return await SettleOrderPaymentAsync(order, demoTxId, order.TotalAmount, currentUserId ?? "SEPAY-DEMO", ct);
    }

    /// <summary>
    /// Retrieves doctor-prescribed additional test orders belonging to the authenticated patient.
    /// </summary>
    /// <param name="currentUserId">Authenticated user or patient identifier.</param>
    /// <param name="onlyPending">When <see langword="true"/>, returns only unpaid orders awaiting payment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of <see cref="PendingAdditionalOrderDto"/> summaries.</returns>
    public async Task<List<PendingAdditionalOrderDto>> GetPatientAdditionalOrdersAsync(
        string currentUserId,
        bool onlyPending,
        CancellationToken ct)
    {
        if (orders == null || string.IsNullOrWhiteSpace(currentUserId)) return [];
        var patientKeys = new HashSet<string>(StringComparer.Ordinal) { currentUserId.Trim() };
        if (patients != null)
        {
            try
            {
                var p = await patients.GetByAccountIdAsync(currentUserId.Trim(), ct)
                        ?? await patients.GetByIdOrCodeAsync(currentUserId.Trim(), ct);
                if (p != null)
                {
                    if (!string.IsNullOrWhiteSpace(p.Id)) patientKeys.Add(p.Id);
                    if (!string.IsNullOrWhiteSpace(p.PatientCode)) patientKeys.Add(p.PatientCode);
                    if (!string.IsNullOrWhiteSpace(p.AccountId)) patientKeys.Add(p.AccountId);
                }
            }
            catch { }
        }

        var list = await orders.GetByPatientIdsAsync(patientKeys, isAdditional: true, limit: 50, ct);
        var results = new List<PendingAdditionalOrderDto>();
        foreach (var order in list)
        {
            if (order.Status is TestOrderStatus.Draft or TestOrderStatus.Cancelled) continue;
            var paid = IsOrderPaid(order);
            if (onlyPending && (paid || order.PaymentDeferred)) continue;

            var invoice = await invoices.GetByOrderIdAsync(order.Id, ct);
            if (!paid && invoice?.Status == InvoiceStatus.Paid) paid = true;
            if (onlyPending && paid) continue;

            Appointment? linkedApt = null;
            if (!string.IsNullOrWhiteSpace(order.AppointmentId))
            {
                linkedApt = await FindAppointmentAsync(order.AppointmentId, ct);
            }

            SePayCheckoutDto? checkout = !paid
                ? await GetOrderCheckoutAsync(order.Id, currentUserId, isPatient: false, ct)
                : null;

            results.Add(new PendingAdditionalOrderDto
            {
                OrderId = order.Id,
                OrderNumber = order.OrderNumber,
                AppointmentId = linkedApt?.Id ?? order.AppointmentId,
                AppointmentCode = linkedApt?.AppointmentCode ?? order.AppointmentId,
                InvoiceId = invoice?.Id ?? order.InvoiceId,
                InvoiceCode = invoice?.InvoiceCode,
                DoctorName = order.DoctorName,
                ClinicalIndication = order.ClinicalIndication,
                Priority = order.Priority == SamplePriority.Stat ? "STAT" : order.Priority.ToString(),
                Status = order.Status.ToString(),
                Paid = paid,
                IsAdditional = order.IsAdditional,
                Amount = order.TotalAmount > 0 ? order.TotalAmount : (invoice?.TotalAmount ?? 0m),
                CreatedAt = order.CreatedAt,
                PaidAt = order.PaidAt ?? invoice?.PaidAt,
                Items = order.Items.Select(i => new PendingAdditionalOrderItemDto
                {
                    TestCode = i.TestCode,
                    TestName = i.TestName,
                    Price = i.Price
                }).ToList(),
                Checkout = checkout
            });
        }
        return results;
    }

    private static bool IsOrderPaid(TestOrder order) =>
        order.PaidAt != null
        || order.Status == TestOrderStatus.PaidPendingSample
        || TestOrderStatusRules.IsSampleCollectedOrLater(order.Status);

    private async Task<bool> SettleOrderPaymentAsync(TestOrder order, string txRef, decimal paidAmount, string actorId, CancellationToken ct)
    {
        if (orders == null) return false;
        var now = DateTime.UtcNow;
        var marked = await orders.TryMarkPaidAsync(order.Id, actorId, now, ct);
        if (marked == null && !IsOrderPaid(order)) return false;

        try
        {
            var inv = await invoices.GetByOrderIdAsync(order.Id, ct);
            if (inv != null && inv.Status != InvoiceStatus.Paid)
            {
                inv.Status = InvoiceStatus.Paid;
                inv.PaidAt = now;
                inv.PaymentMethod = PaymentMethod.BankingQR;
                inv.TransactionReference = txRef;
                if (paidAmount > 0)
                {
                    inv.TotalAmount = paidAmount;
                    if (inv.SubTotal <= 0) inv.SubTotal = paidAmount;
                }
                inv.ReceiptNumber ??= $"REC-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
                await invoices.UpdateAsync(inv, ct);
            }
            else if (inv == null)
            {
                var linkedApt = !string.IsNullOrWhiteSpace(order.AppointmentId)
                    ? await FindAppointmentAsync(order.AppointmentId, ct)
                    : null;
                var newInv = new Invoice
                {
                    InvoiceCode = $"INV-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                    PatientId = !string.IsNullOrWhiteSpace(linkedApt?.PatientId) ? linkedApt.PatientId : order.PatientId,
                    PatientName = order.PatientName,
                    AppointmentId = linkedApt?.Id ?? order.AppointmentId,
                    AppointmentCode = linkedApt?.AppointmentCode,
                    OrderId = order.Id,
                    OrderNumber = order.OrderNumber,
                    Items = order.Items.Select(i => new InvoiceItem
                    {
                        ItemCode = i.TestCode,
                        ItemName = i.TestName,
                        Quantity = 1,
                        UnitPrice = i.Price
                    }).ToList(),
                    SubTotal = paidAmount > 0 ? paidAmount : order.TotalAmount,
                    TotalAmount = paidAmount > 0 ? paidAmount : order.TotalAmount,
                    Status = InvoiceStatus.Paid,
                    PaymentMethod = PaymentMethod.BankingQR,
                    TransactionReference = txRef,
                    ReceiptNumber = $"REC-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                    PaidAt = now,
                    CreatedAt = now
                };
                await invoices.CreateAsync(newInv, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to update supplementary invoice for order {OrderNumber}", order.OrderNumber);
        }

        if (notifications != null)
        {
            try
            {
                await notifications.CreateNotificationAsync(new CreateNotificationDto
                {
                    UserId = "ROLE_LAB",
                    Role = RoleNames.Lab,
                    Title = $"Chỉ định bổ sung #{order.OrderNumber} đã thanh toán",
                    Message = $"Bệnh nhân {order.PatientName} đã thanh toán chỉ định bổ sung #{order.OrderNumber} qua SePay VietQR. Vui lòng tiếp nhận và lấy mẫu.",
                    Type = "TestOrderCreated",
                    ReferenceId = order.Id
                }, ct);

                if (!string.IsNullOrWhiteSpace(order.PatientId))
                {
                    await notifications.CreateNotificationAsync(new CreateNotificationDto
                    {
                        UserId = order.PatientId,
                        Role = RoleNames.Patient,
                        Title = $"Thanh toán thành công #{order.OrderNumber}",
                        Message = $"Đã nhận thanh toán cho chỉ định bổ sung #{order.OrderNumber}. Phiếu xét nghiệm đã được chuyển sang Phòng Lab.",
                        Type = "AdditionalTestPaid",
                        ReferenceId = order.Id
                    }, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to send payment confirmation notifications for order {OrderNumber}", order.OrderNumber);
            }
        }

        logger.LogInformation("Additional order {OrderNumber} settled via SePay transaction {TxRef}", order.OrderNumber, txRef);
        return true;
    }

    private string BuildOrderPaymentCode(string orderNumber)
    {
        var prefix = string.IsNullOrWhiteSpace(options.Value.PaymentPrefix) ? "SEVQR" : options.Value.PaymentPrefix.Trim();
        var compact = Regex.Replace(orderNumber ?? string.Empty, "[^A-Za-z0-9]", "").ToUpperInvariant();
        if (!compact.StartsWith("ORD", StringComparison.Ordinal))
            compact = "ORD" + compact;
        return prefix + compact;
    }

    private async Task<TestOrder?> MatchOrderAsync(SePayWebhookPayload payload, CancellationToken ct)
    {
        if (orders == null) return null;
        var haystack = $"{payload.Code} {payload.Content}";
        var prefix = string.IsNullOrWhiteSpace(options.Value.PaymentPrefix) ? "SEVQR" : options.Value.PaymentPrefix.Trim();
        var prefixed = Regex.Match(haystack, Regex.Escape(prefix) + @"ORD(\d{8})(\d+)", RegexOptions.IgnoreCase);
        if (prefixed.Success)
        {
            var normalized = $"ORD-{prefixed.Groups[1].Value}-{prefixed.Groups[2].Value}";
            var found = await orders.GetByOrderNumberAsync(normalized, ct);
            if (found != null) return found;
        }

        foreach (Match match in OrderCodePattern.Matches(haystack))
        {
            var compact = Regex.Replace(match.Value, "[^A-Za-z0-9]", "").ToUpperInvariant();
            if (compact.Length >= 12 && compact.StartsWith("ORD", StringComparison.Ordinal))
            {
                var normalized = $"ORD-{compact[3..11]}-{compact[11..]}";
                var found = await orders.GetByOrderNumberAsync(normalized, ct);
                if (found != null) return found;
            }
        }
        return null;
    }

    private async Task<TestOrder?> FindOrderAsync(string idOrNumber, CancellationToken ct)
    {
        if (orders == null) return null;
        return await orders.GetByIdAsync(idOrNumber, ct) ?? await orders.GetByOrderNumberAsync(idOrNumber, ct);
    }

    private string BuildPaymentCode(string appointmentCode)
    {
        var prefix = string.IsNullOrWhiteSpace(options.Value.PaymentPrefix) ? "SEVQR" : options.Value.PaymentPrefix.Trim();
        var compact = Regex.Replace(appointmentCode ?? string.Empty, "[^A-Za-z0-9]", "").ToUpperInvariant();
        if (compact.StartsWith("APT", StringComparison.Ordinal))
            compact = compact[3..];
        return prefix + compact;
    }

    private async Task<Appointment?> MatchAppointmentAsync(SePayWebhookPayload payload, CancellationToken ct)
    {
        var haystack = $"{payload.Code} {payload.Content}";
        var prefix = string.IsNullOrWhiteSpace(options.Value.PaymentPrefix) ? "SEVQR" : options.Value.PaymentPrefix.Trim();
        var prefixed = Regex.Match(haystack, Regex.Escape(prefix) + @"(\d{6})(\d+)", RegexOptions.IgnoreCase);
        if (prefixed.Success)
        {
            var fromPrefix = "APT-" + prefixed.Groups[1].Value + "-" + prefixed.Groups[2].Value;
            var found = await appointments.GetByCodeAsync(fromPrefix, ct);
            if (found != null) return found;
        }

        foreach (Match match in AppointmentCodePattern.Matches(haystack))
        {
            var found = await FindByCodeTokenAsync(match.Value, ct);
            if (found != null) return found;
        }
        return null;
    }

    private async Task<Appointment?> FindByCodeTokenAsync(string token, CancellationToken ct)
    {
        var direct = await appointments.GetByCodeAsync(token, ct);
        if (direct != null) return direct;

        var compact = Regex.Replace(token, "[^A-Za-z0-9]", "");
        if (compact.Length >= 13 && compact.StartsWith("APT", StringComparison.OrdinalIgnoreCase))
        {
            var normalized = "APT-" + compact[3..9] + "-" + compact[9..];
            return await appointments.GetByCodeAsync(normalized, ct);
        }
        return null;
    }

    private Task<Appointment?> FindAppointmentAsync(string idOrCode, CancellationToken ct)
    {
        return FindCore(idOrCode, ct);

        async Task<Appointment?> FindCore(string value, CancellationToken token)
        {
            var byId = await appointments.GetByIdAsync(value, token);
            if (byId != null) return byId;
            return await appointments.GetByCodeAsync(value, token);
        }
    }

    private async Task<DoctorShift?> FindDutyShiftAsync(Appointment appointment, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(appointment.DoctorId)) return null;
        var shifts = await appointments.GetDoctorShiftsAsync(appointment.DoctorId, appointment.AppointmentDate, ct);
        return shifts.FirstOrDefault(shift => ShiftCovers(appointment.StartTime, shift)) ?? shifts.FirstOrDefault();
    }

    private static bool ShiftCovers(TimeSpan time, DoctorShift shift)
    {
        var startStr = shift.ShiftStart;
        var endStr = shift.ShiftEnd;
        if (string.IsNullOrWhiteSpace(startStr) || string.IsNullOrWhiteSpace(endStr))
        {
            var sType = shift.ShiftType?.Trim().ToLowerInvariant();
            (startStr, endStr) = sType switch
            {
                "afternoon" => ("13:00", "17:00"),
                "evening" => ("17:30", "20:30"),
                "fullday" or "full_day" or "full-day" => ("07:00", "17:00"),
                _ => ("07:00", "11:30")
            };
        }

        if (!TimeSpan.TryParse(startStr, out var start) || !TimeSpan.TryParse(endStr, out var end))
            return false;
        return time >= start && time < end;
    }

    private static string FirstText(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return string.Empty;
    }

    private async Task<decimal> ResolveAmountAsync(Appointment appointment, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(appointment.PackageId)) return 0;
        var package = await packages.GetByIdOrCodeAsync(appointment.PackageId, includeInactive: true, ct);
        if (package == null) return 0;
        return package.Price < 0 ? 0 : package.Price;
    }
}
