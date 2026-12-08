using System.Text.RegularExpressions;
using BMS.Application.DTOs.AuditLogs;
using BMS.Application.DTOs.Laboratory;
using BMS.Application.DTOs.Notifications;
using BMS.Application.Interfaces;
using BMS.Core.Constants;
using BMS.Core.Entities;
using BMS.Core.Exceptions;
using BMS.Core.Interfaces;
using BMS.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace BMS.Application.Services;

/// <inheritdoc />
/// <remarks>
/// WHY rewritten (Đợt 3): the old service trusted DoctorId and Price from the body, defaulted the price to the
/// client value, had no ICD-10, put every order straight into "Ordered" and pre-created specimen slots in the
/// in-memory BmsDbContext before payment. Rules now: TIEU-CHI Đợt 3 Bước 1 and QĐ10.
/// </remarks>
public sealed partial class TestOrderService(
    ITestOrderRepository orders,
    IPatientRepository patients,
    IUserRepository users,
    IServicePackageRepository packages,
    ISequenceGenerator sequences,
    ISpecimenRepository specimens,
    ITestResultRepository results,
    IAuditLogService audit,
    IOrderRefundService refunds,
    TimeProvider clock,
    ILogger<TestOrderService> logger,
    IAppointmentRepository? appointments = null,
    INotificationService? notifications = null,
    IInvoiceRepository? invoices = null) : ITestOrderService
{
    /// <summary>ICD-10 format accepted (GAP C4; QĐ C7: format only, no WHO list lookup).</summary>
    [GeneratedRegex(@"^[A-Z][0-9]{2}(\.[0-9]{1,2})?$")]
    public static partial Regex Icd10();

    private const int MaxOrdersPerDay = 9999;

    /// <inheritdoc />
    public async Task<IReadOnlyList<TestCatalogItemDto>> GetAvailableCatalogAsync(CancellationToken ct = default)
    {
        var paged = await packages.SearchAsync(new ServicePackageQuery(null, true, null, null, "Code", false, 1, 200), ct);
        return paged.Items.Select(pkg =>
        {
            var tube = TubeRules.For(pkg.Code, pkg.Name, pkg.Category);
            return new TestCatalogItemDto
            {
                Code = pkg.Code,
                Name = pkg.Name,
                Category = pkg.Category ?? string.Empty,
                TubeType = tube.TubeType,
                TubeColor = tube.Color,
                VolumeMl = 0,
                TurnaroundTime = string.Empty,
                PreparationNotes = pkg.PreparationNotes ?? string.Empty,
                FastingRequired = IsFasting(pkg.PreparationNotes),
                FastingHours = FastingHours(pkg.PreparationNotes),
                Price = pkg.Price
            };
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TestOrderResponseDto>> GetOrdersAsync(string? patientId = null, string? doctorId = null,
        string? status = null, CancellationToken ct = default)
    {
        TestOrderStatus? parsed = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<TestOrderStatus>(status, true, out var s) || !Enum.IsDefined(s))
                throw new DomainValidationException("ORDER_STATUS_INVALID", "Trạng thái đơn không hợp lệ.");
            parsed = s;
        }
        var list = await orders.GetAllAsync(patientId, doctorId, parsed, 200, ct);
        return list.Select(Map).ToList();
    }

    /// <inheritdoc />
    public async Task<TestOrderResponseDto?> GetOrderByIdAsync(string id, CancellationToken ct = default)
    {
        var order = await FindAsync(id, ct);
        return order == null ? null : Map(order);
    }

    /// <inheritdoc />
    public async Task<TestOrderResponseDto> CreateTestOrderAsync(CreateTestOrderRequestDto request, string doctorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(doctorUserId)) throw new ForbiddenAccessException();

        var icd = request.SaveAsDraft
            ? NormalizeIcd10Codes(request.Icd10Codes, request.Icd10Code, required: false)
            : NormalizeIcd10(request);

        if (request.Items == null || request.Items.Count == 0)
            throw new DomainValidationException("ORDER_ITEMS_REQUIRED", "Vui lòng chọn ít nhất một xét nghiệm.");
        var priority = ParsePriority(request.Priority);

        var patient = await patients.GetByIdOrCodeAsync(request.PatientId.Trim(), ct)
                      ?? throw new ResourceNotFoundException("PATIENT_NOT_FOUND", "Không tìm thấy bệnh nhân.");

        var codes = request.Items.Select(i => (i.TestCode ?? string.Empty).Trim().ToUpperInvariant())
            .Where(c => c.Length > 0).Distinct().ToList();
        if (codes.Count == 0)
            throw new DomainValidationException("ORDER_ITEMS_REQUIRED", "Vui lòng chọn ít nhất một xét nghiệm.");

        var extraCodes = request.IsAdditional
            ? new List<string>()
            : (request.AdditionalTestCodes ?? [])
                .Select(c => (c ?? string.Empty).Trim().ToUpperInvariant())
                .Where(c => c.Length > 0 && !codes.Contains(c, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

        var allLookupCodes = codes.Concat(extraCodes).Distinct(StringComparer.Ordinal).ToList();
        var catalog = (await packages.GetActiveByCodesAsync(allLookupCodes, ct)).ToDictionary(p => p.Code, StringComparer.Ordinal);
        var missing = allLookupCodes.Where(c => !catalog.ContainsKey(c)).ToList();
        if (missing.Count > 0)
            throw new DomainValidationException("ORDER_TEST_NOT_IN_CATALOG",
                $"Không tìm thấy xét nghiệm trong danh mục: {string.Join(", ", missing)}.");

        var items = BuildOrderItems(codes, catalog);
        var doctor = await users.GetByIdAsync(doctorUserId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var localDate = ClinicTime.LocalDate(now);
        var seq = await sequences.NextAsync($"order:{localDate:yyyy-MM-dd}", ct);
        if (seq > MaxOrdersPerDay) throw new SequenceExhaustedException("ORD-");

        Appointment? targetApt = null;
        if (appointments != null)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(request.AppointmentId))
                {
                    targetApt = await appointments.GetByIdAsync(request.AppointmentId.Trim(), ct)
                             ?? await appointments.GetByCodeAsync(request.AppointmentId.Trim(), ct);
                }
                if (targetApt == null)
                {
                    var todayList = await appointments.GetTodayQueueAppointmentsAsync(null, doctorUserId, ct);
                    targetApt = todayList.FirstOrDefault(a =>
                        a.Status == AppointmentStatus.InProgress &&
                        (string.Equals(a.PatientId, patient.Id, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(a.PatientId, patient.PatientCode, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrWhiteSpace(patient.AccountId) && string.Equals(a.PatientId, patient.AccountId, StringComparison.OrdinalIgnoreCase))));
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not resolve appointment while creating test order");
            }
        }

        var isStat = priority == SamplePriority.Stat;
        var isAdditionalOrder = request.IsAdditional;
        var appointmentPrepaid = !isAdditionalOrder && targetApt != null &&
            (targetApt.PaidAt != null || targetApt.Status is AppointmentStatus.Confirmed or AppointmentStatus.CheckedIn or AppointmentStatus.InProgress or AppointmentStatus.Completed);

        var initialStatus = request.SaveAsDraft
            ? TestOrderStatus.Draft
            : (appointmentPrepaid ? TestOrderStatus.PaidPendingSample : TestOrderStatus.AwaitingPayment);

        var order = new TestOrder
        {
            OrderNumber = $"ORD-{localDate:yyyyMMdd}-{seq:D4}",
            PatientId = patient.Id,
            AppointmentId = string.IsNullOrWhiteSpace(request.AppointmentId) ? targetApt?.Id : request.AppointmentId.Trim(),
            PatientName = patient.FullName,
            PatientGender = patient.GenderString,
            PatientAge = AgeOn(patient.DateOfBirth, localDate),
            DoctorId = doctorUserId,
            DoctorName = doctor?.FullName ?? string.Empty,
            Priority = priority,
            Status = initialStatus,
            PaymentDeferred = !request.SaveAsDraft && !appointmentPrepaid && isStat,
            PaidAt = (!request.SaveAsDraft && appointmentPrepaid) ? (targetApt?.PaidAt ?? now) : null,
            IsAdditional = isAdditionalOrder,
            ParentOrderId = string.IsNullOrWhiteSpace(request.ParentOrderId) ? null : request.ParentOrderId.Trim(),
            Icd10Codes = icd,
            ClinicalIndication = request.ClinicalIndication.Trim(),
            SpecialInstructions = string.IsNullOrWhiteSpace(request.SpecialInstructions) ? null : request.SpecialInstructions.Trim(),
            ScheduledDate = request.ScheduledDate ?? localDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            TotalAmount = items.Sum(i => i.Price),
            FastingRequired = items.Any(i => IsFasting(i.PreparationNotes)),
            FastingHours = items.Select(i => FastingHours(i.PreparationNotes)).DefaultIfEmpty(0).Max(),
            Items = items,
            CreatedBy = doctorUserId,
            CreatedAt = now
        };

        Invoice? primaryInvoice = null;
        if (!request.SaveAsDraft && isAdditionalOrder)
        {
            primaryInvoice = await CreateSupplementaryInvoiceAsync(order, targetApt, patient, now, ct);
            if (primaryInvoice != null) order.InvoiceId = primaryInvoice.Id;
        }

        await orders.InsertAsync(order, ct);

        TestOrder? additionalOrder = null;
        Invoice? additionalInvoice = null;

        if (!request.SaveAsDraft)
        {
            if (!isAdditionalOrder && appointments != null && targetApt != null && targetApt.Status != AppointmentStatus.Completed)
            {
                try
                {
                    targetApt.Status = AppointmentStatus.Completed;
                    targetApt.ConsultationEndTime = now;
                    targetApt.UpdatedAt = now;
                    await appointments.UpdateAsync(targetApt, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not auto-complete appointment for order {OrderNumber}", order.OrderNumber);
                }
            }

            if (isAdditionalOrder)
            {
                await NotifyAdditionalOrderAsync(order, targetApt, patient, isStat, ct);
            }
            else if (notifications != null)
            {
                try
                {
                    await notifications.CreateNotificationAsync(new CreateNotificationDto
                    {
                        UserId = "ROLE_LAB",
                        Role = RoleNames.Lab,
                        Title = $"Y lệnh xét nghiệm mới #{order.OrderNumber}",
                        Message = $"BS. {order.DoctorName} vừa chỉ định xét nghiệm #{order.OrderNumber} cho bệnh nhân {order.PatientName}. Vui lòng vào Tiếp Nhận Chỉ Định & Barcode để xác nhận và sinh mã vạch.",
                        Type = "TestOrderCreated",
                        ReferenceId = order.Id
                    }, ct);

                    if (!string.IsNullOrWhiteSpace(order.PatientId))
                    {
                        await notifications.CreateNotificationAsync(new CreateNotificationDto
                        {
                            UserId = order.PatientId,
                            Role = RoleNames.Patient,
                            Title = $"Chỉ định xét nghiệm #{order.OrderNumber}",
                            Message = $"Bác sĩ đã tạo phiếu chỉ định xét nghiệm #{order.OrderNumber}. Vui lòng đến khu vực lấy mẫu.",
                            Type = "TestOrderCreated",
                            ReferenceId = order.Id
                        }, ct);
                    }
                }
                catch (Exception ex) { logger.LogWarning(ex, "Failed to send test order notifications"); }
            }

            if (!isAdditionalOrder && extraCodes.Count > 0)
            {
                var addonSeq = await sequences.NextAsync($"order:{localDate:yyyy-MM-dd}", ct);
                if (addonSeq > MaxOrdersPerDay) throw new SequenceExhaustedException("ORD-");

                var addonItems = BuildOrderItems(extraCodes, catalog);
                additionalOrder = new TestOrder
                {
                    OrderNumber = $"ORD-{localDate:yyyyMMdd}-{addonSeq:D4}",
                    PatientId = patient.Id,
                    AppointmentId = order.AppointmentId,
                    PatientName = patient.FullName,
                    PatientGender = patient.GenderString,
                    PatientAge = order.PatientAge,
                    DoctorId = doctorUserId,
                    DoctorName = order.DoctorName,
                    Priority = priority,
                    Status = TestOrderStatus.AwaitingPayment,
                    PaymentDeferred = isStat,
                    IsAdditional = true,
                    ParentOrderId = order.Id,
                    Icd10Codes = icd,
                    ClinicalIndication = $"Chỉ định bổ sung: {request.ClinicalIndication.Trim()}",
                    SpecialInstructions = order.SpecialInstructions,
                    ScheduledDate = order.ScheduledDate,
                    TotalAmount = addonItems.Sum(i => i.Price),
                    FastingRequired = addonItems.Any(i => IsFasting(i.PreparationNotes)),
                    FastingHours = addonItems.Select(i => FastingHours(i.PreparationNotes)).DefaultIfEmpty(0).Max(),
                    Items = addonItems,
                    CreatedBy = doctorUserId,
                    CreatedAt = now
                };

                additionalInvoice = await CreateSupplementaryInvoiceAsync(additionalOrder, targetApt, patient, now, ct);
                if (additionalInvoice != null) additionalOrder.InvoiceId = additionalInvoice.Id;

                await orders.InsertAsync(additionalOrder, ct);
                await NotifyAdditionalOrderAsync(additionalOrder, targetApt, patient, isStat, ct);
            }
        }

        logger.LogInformation("Test order {OrderNumber} created by doctor {DoctorId} for {Patient} ({Priority}, {Status}, {Count} tests, Additional={Additional})",
            order.OrderNumber, doctorUserId, PiiMasker.MaskName(order.PatientName), order.Priority, order.Status, items.Count, order.IsAdditional);
        var response = Map(order, primaryInvoice?.InvoiceCode);
        if (additionalOrder != null)
        {
            response.AdditionalOrder = Map(additionalOrder, additionalInvoice?.InvoiceCode);
        }
        return response;
    }

    /// <inheritdoc />
    public async Task<TestOrderResponseDto> UpdateOrderStatusAsync(string id, UpdateTestOrderStatusRequestDto request,
        string actorUserId, bool actorIsManager, CancellationToken ct = default)
    {
        if (!Enum.TryParse<TestOrderStatus>(request.Status?.Trim(), true, out var target) || !Enum.IsDefined(target))
            throw new DomainValidationException("ORDER_STATUS_INVALID", "Trạng thái đơn không hợp lệ.");

        if (target != TestOrderStatus.Cancelled)
            throw new ForbiddenAccessException("Chỉ được hủy đơn; các trạng thái khác do hệ thống tự cập nhật.");

        var order = await FindAsync(id, ct) ?? throw new ResourceNotFoundException("ORDER_NOT_FOUND", "Không tìm thấy đơn xét nghiệm.");
        var note = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        TestOrderStatus[] from;
        if (actorIsManager)
        {
            if (note == null || note.Length < MinCancelReasonLength)
                throw new DomainValidationException("CANCEL_REASON_REQUIRED",
                    $"Quản lý hủy đơn phải ghi lý do (tối thiểu {MinCancelReasonLength} ký tự).");
            from = TestOrderStatusRules.ManagerCancellable;
        }
        else
        {
            if (!string.Equals(order.DoctorId, actorUserId, StringComparison.Ordinal))
                throw new ForbiddenAccessException("Bác sĩ chỉ được hủy đơn do chính mình chỉ định.");
            from = TestOrderStatusRules.BeforeCollection;
        }
        ThrowIfNotCancellable(order.Status, actorIsManager);
        if (actorIsManager && TestOrderStatusRules.IsSampleCollectedOrLater(order.Status))
            await ThrowIfAnyResultSignedAsync(order, ct);

        var now = clock.GetUtcNow().UtcDateTime;
        var updated = await orders.TryTransitionAsync(order.Id, from, TestOrderStatus.Cancelled, actorUserId, now, note, ct);
        if (updated == null)
        {
            var current = await orders.GetByIdAsync(order.Id, ct);
            ThrowIfNotCancellable(current?.Status ?? order.Status, actorIsManager);
            throw new ConflictStateException("ORDER_STATE_CHANGED", "Đơn vừa được cập nhật, vui lòng tải lại.");
        }
        var role = actorIsManager ? RoleNames.Manager : RoleNames.Doctor;
        var actorName = (await users.GetByIdAsync(actorUserId, ct))?.FullName;
        await audit.LogAsync(new CreateAuditLogDto
        {
            UserId = actorUserId, UserName = actorName, UserRole = role,
            Action = "ORDER_CANCELLED", Category = "DATA_CHANGE",
            Severity = TestOrderStatusRules.IsSampleCollectedOrLater(order.Status) ? "WARNING" : "INFO",
            TargetEntity = "TestOrder", EntityId = updated.OrderNumber,
            Details = $"{order.Status} -> Cancelled; paid={(order.PaidAt != null ? "yes" : "no")}; reason: {note ?? "-"}"
        }, ct);
        logger.LogInformation("Test order {OrderNumber} cancelled by {ActorId} ({Role}) from {From}", updated.OrderNumber, actorUserId,
            role, order.Status);

        var collected = TestOrderStatusRules.IsSampleCollectedOrLater(order.Status)
                        || (await specimens.GetByOrderAsync(updated.OrderNumber, ct)).Count > 0;
        if (updated.PaidAt == null && invoices != null)
        {
            await invoices.VoidUnpaidByOrderIdAsync(updated.Id, ct);
        }
        var refund = await refunds.OnOrderCancelledAsync(updated, collected, new Actor(actorUserId, actorName, role), note, ct);
        var dto = Map(updated);
        dto.RefundCode = refund?.RefundCode;
        dto.RefundNote = refund != null
            ? "Đã tạo yêu cầu hoàn tiền, chờ Quản lý duyệt."
            : updated.PaidAt != null && collected ? "Mẫu đã lấy: không hoàn tiền tự động; Quản lý xử lý ngoại lệ." : null;
        return dto;
    }

    /// <summary>Minimum length of the Manager's cancel reason.</summary>
    public const int MinCancelReasonLength = 5;

    /// <summary>Quy trình Đợt 3A Q5: once any result of the order is signed the order is read-only (409 ORDER_RESULT_SIGNED).</summary>
    /// <remarks>
    /// Limitation: results live in another collection, so a signature landing between this check and the conditional
    /// cancel is not excluded atomically. The window is milliseconds and the cancel is audited; step 5 (result
    /// entry/signing) will close it by refusing to sign a cancelled order.
    /// </remarks>
    private async Task ThrowIfAnyResultSignedAsync(TestOrder order, CancellationToken ct)
    {
        var tubes = await specimens.GetByOrderAsync(order.OrderNumber, ct);
        var sampleKeys = tubes.SelectMany(t => new[] { t.Id, t.Barcode }).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
        if (await results.AnySignedForOrderAsync(sampleKeys, [order.Id, order.OrderNumber], ct))
            throw new ConflictStateException("ORDER_RESULT_SIGNED", "Đơn đã có kết quả được ký duyệt, chỉ được xem, không thể hủy.");
    }

    /// <inheritdoc />
    public async Task<TestOrderResponseDto> SubmitDraftAsync(string id, SubmitTestOrderRequestDto request, string doctorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(doctorUserId)) throw new ForbiddenAccessException();
        var order = await FindAsync(id, ct) ?? throw new ResourceNotFoundException("ORDER_NOT_FOUND", "Không tìm thấy đơn xét nghiệm.");
        if (!string.Equals(order.DoctorId, doctorUserId, StringComparison.Ordinal))
            throw new ForbiddenAccessException("Bác sĩ chỉ được gửi đơn nháp do chính mình tạo.");
        if (order.Status != TestOrderStatus.Draft)
            throw new ConflictStateException("ORDER_NOT_DRAFT", "Đơn không còn ở trạng thái nháp.");

        var icd = NormalizeIcd10Codes(order.Icd10Codes.Concat(request.Icd10Codes ?? []), request.Icd10Code, required: true);
        var deferred = order.Priority == SamplePriority.Stat;
        var now = clock.GetUtcNow().UtcDateTime;
        var submitted = await orders.TrySubmitDraftAsync(order.Id, doctorUserId, icd, deferred, now, ct)
                        ?? throw new ConflictStateException("ORDER_NOT_DRAFT", "Đơn vừa được gửi hoặc hủy, vui lòng tải lại.");
        Invoice? supplementaryInvoice = null;
        if (submitted.IsAdditional)
        {
            var patient = await patients.GetByIdOrCodeAsync(submitted.PatientId, ct);
            Appointment? linkedApt = null;
            if (appointments != null && !string.IsNullOrWhiteSpace(submitted.AppointmentId))
            {
                try
                {
                    linkedApt = await appointments.GetByIdAsync(submitted.AppointmentId, ct)
                             ?? await appointments.GetByCodeAsync(submitted.AppointmentId, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not resolve appointment while submitting additional draft order {OrderNumber}", submitted.OrderNumber);
                }
            }

            if (patient != null)
            {
                if (string.IsNullOrWhiteSpace(submitted.InvoiceId))
                {
                    supplementaryInvoice = await CreateSupplementaryInvoiceAsync(submitted, linkedApt, patient, now, ct);
                }
                await NotifyAdditionalOrderAsync(submitted, linkedApt, patient, deferred, ct);
            }
        }

        logger.LogInformation("Draft order {OrderNumber} submitted by doctor {DoctorId} ({Count} ICD-10 codes)",
            submitted.OrderNumber, doctorUserId, icd.Count);
        return Map(submitted, supplementaryInvoice?.InvoiceCode);
    }

    private static void ThrowIfNotCancellable(TestOrderStatus status, bool manager)
    {
        if (status == TestOrderStatus.Cancelled)
            throw new ConflictStateException("ORDER_ALREADY_CANCELLED", "Đơn đã được hủy trước đó.");
        if (status == TestOrderStatus.Completed)
            throw new ConflictStateException("ORDER_COMPLETED", "Đơn đã hoàn tất, không thể hủy.");
        if (!manager && TestOrderStatusRules.IsSampleCollectedOrLater(status))
            throw new ConflictStateException("ORDER_SAMPLE_COLLECTED", "Mẫu đã được lấy, không thể hủy đơn. Vui lòng liên hệ Quản lý.");
    }

    private async Task<TestOrder?> FindAsync(string id, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(id) ? null : await orders.GetByIdAsync(id, ct) ?? await orders.GetByOrderNumberAsync(id, ct);

    /// <summary>Merges, trims and upper-cases ICD-10 codes; throws 400 MSG-ERR-DOC-01 if none or any malformed.</summary>
    public static List<string> NormalizeIcd10(CreateTestOrderRequestDto request) =>
        NormalizeIcd10Codes(request.Icd10Codes, request.Icd10Code, required: true);

    /// <summary>
    /// Merges, trims, upper-cases and de-duplicates ICD-10 codes. Any malformed code → 400 MSG-ERR-DOC-01; none at all
    /// → 400 MSG-ERR-DOC-01 only when <paramref name="required"/> (drafts may have none, Quy trình Đợt 3A Q4).
    /// </summary>
    public static List<string> NormalizeIcd10Codes(IEnumerable<string?>? codes, string? single, bool required)
    {
        var raw = (codes ?? []).Append(single)
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim().ToUpperInvariant()).Distinct().ToList();
        if (raw.Count == 0 && required)
            throw new DomainValidationException("MSG-ERR-DOC-01", "Vui lòng nhập ít nhất một mã chẩn đoán ICD-10.");
        var bad = raw.Where(c => !Icd10().IsMatch(c)).ToList();
        if (bad.Count > 0)
            throw new DomainValidationException("MSG-ERR-DOC-01", $"Mã ICD-10 không đúng định dạng: {string.Join(", ", bad)} (ví dụ đúng: E11.9).");
        return raw;
    }

    private static SamplePriority ParsePriority(string? value) => (value ?? "Routine").Trim().ToUpperInvariant() switch
    {
        "" or "ROUTINE" or "NORMAL" => SamplePriority.Normal,
        "URGENT" => SamplePriority.Urgent,
        "STAT" => SamplePriority.Stat,
        _ => throw new DomainValidationException("ORDER_PRIORITY_INVALID", "Mức ưu tiên phải là Routine, Urgent hoặc STAT.")
    };

    private static int AgeOn(DateTime? dob, DateOnly today)
    {
        if (dob == null) return 0;
        var birth = DateOnly.FromDateTime(dob.Value);
        var age = today.Year - birth.Year;
        if (birth > today.AddYears(-age)) age--;
        return Math.Max(0, age);
    }

    private static bool IsFasting(string? notes) =>
        !string.IsNullOrEmpty(notes) && (notes.Contains("fast", StringComparison.OrdinalIgnoreCase) || notes.Contains("nhịn ăn", StringComparison.OrdinalIgnoreCase));

    private static int FastingHours(string? notes) =>
        !IsFasting(notes) ? 0 : notes!.Contains("12") ? 12 : notes.Contains('8') ? 8 : 0;

    private static List<TestOrderItem> BuildOrderItems(IEnumerable<string> selectedCodes, Dictionary<string, ServicePackage> catalog) =>
        selectedCodes.Select(c =>
        {
            var pkg = catalog[c];
            var tube = TubeRules.For(pkg.Code, pkg.Name, pkg.Category);
            return new TestOrderItem
            {
                TestCode = pkg.Code,
                TestName = pkg.Name,
                Category = pkg.Category ?? string.Empty,
                TubeType = tube.TubeType,
                TubeColor = tube.Color,
                VolumeMl = 0,
                TurnaroundTime = string.Empty,
                PreparationNotes = pkg.PreparationNotes ?? string.Empty,
                Price = pkg.Price
            };
        }).ToList();

    /// <summary>
    /// Automatically creates an unpaid supplementary invoice linked to an additional test order
    /// so Receptionists can collect payment at the billing counter before forwarding to the lab.
    /// </summary>
    private async Task<Invoice?> CreateSupplementaryInvoiceAsync(TestOrder addonOrder, Appointment? linkedApt, Patient patient, DateTime now, CancellationToken ct)
    {
        if (invoices == null) return null;
        try
        {
            var invoicePatientId = !string.IsNullOrWhiteSpace(linkedApt?.PatientId)
                ? linkedApt.PatientId
                : (!string.IsNullOrWhiteSpace(patient.AccountId) ? patient.AccountId : patient.Id);

            var inv = new Invoice
            {
                InvoiceCode = $"INV-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                PatientId = invoicePatientId,
                PatientName = addonOrder.PatientName,
                PatientPhone = patient.PhoneNumber,
                AppointmentId = linkedApt?.Id ?? addonOrder.AppointmentId,
                AppointmentCode = linkedApt?.AppointmentCode,
                OrderId = addonOrder.Id,
                OrderNumber = addonOrder.OrderNumber,
                IsAdditional = true,
                Items = addonOrder.Items.Select(i => new InvoiceItem
                {
                    ItemCode = i.TestCode,
                    ItemName = $"[Chỉ định bổ sung] {i.TestName}",
                    Quantity = 1,
                    UnitPrice = i.Price
                }).ToList(),
                SubTotal = addonOrder.TotalAmount,
                DiscountAmount = 0,
                TotalAmount = addonOrder.TotalAmount,
                Status = InvoiceStatus.Unpaid,
                PaymentMethod = PaymentMethod.BankingQR,
                CreatedAt = now
            };
            return await invoices.CreateAsync(inv, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to auto-create supplementary invoice for order {OrderNumber}", addonOrder.OrderNumber);
            return null;
        }
    }

    /// <summary>
    /// Dispatches notifications to the Patient, Receptionist billing counter, and (for STAT orders) the Lab
    /// when a doctor issues an additional test order requiring supplementary payment.
    /// </summary>
    private async Task NotifyAdditionalOrderAsync(TestOrder addonOrder, Appointment? linkedApt, Patient patient, bool isStat, CancellationToken ct)
    {
        if (notifications == null) return;
        try
        {
            var patientNotifyId = !string.IsNullOrWhiteSpace(patient.AccountId)
                ? patient.AccountId
                : (!string.IsNullOrWhiteSpace(linkedApt?.PatientId) ? linkedApt.PatientId : addonOrder.PatientId);
            var pkgSummary = string.Join(", ", addonOrder.Items.Select(i => i.TestName).Distinct());

            if (!string.IsNullOrWhiteSpace(patientNotifyId))
            {
                await notifications.CreateNotificationAsync(new CreateNotificationDto
                {
                    UserId = patientNotifyId,
                    Role = RoleNames.Patient,
                    Title = $"Chỉ định xét nghiệm bổ sung #{addonOrder.OrderNumber}",
                    Message = $"BS. {addonOrder.DoctorName} vừa chỉ định thêm: {pkgSummary} ({addonOrder.TotalAmount:N0} đ). Vui lòng đến quầy Lễ tân hoặc quét mã VietQR để hoàn tất thanh toán trước khi lấy mẫu.",
                    Type = "AdditionalTestPaymentRequired",
                    ReferenceId = addonOrder.Id
                }, ct);
            }

            await notifications.CreateNotificationAsync(new CreateNotificationDto
            {
                UserId = "ROLE_RECEPTIONIST",
                Role = RoleNames.Receptionist,
                Title = $"Chỉ định bổ sung #{addonOrder.OrderNumber} chờ thu phí",
                Message = $"BS. {addonOrder.DoctorName} vừa chỉ định thêm xét nghiệm ({pkgSummary}) cho bệnh nhân {addonOrder.PatientName} ({addonOrder.TotalAmount:N0} đ). Vui lòng thu phí tại Quầy Thu Viện Phí để chuyển phiếu sang Phòng Lab.",
                Type = "AdditionalTestPaymentRequired",
                ReferenceId = addonOrder.Id
            }, ct);

            if (isStat)
            {
                await notifications.CreateNotificationAsync(new CreateNotificationDto
                {
                    UserId = "ROLE_LAB",
                    Role = RoleNames.Lab,
                    Title = $"[STAT] Chỉ định bổ sung khẩn #{addonOrder.OrderNumber}",
                    Message = $"BS. {addonOrder.DoctorName} vừa chỉ định bổ sung khẩn (STAT) #{addonOrder.OrderNumber} cho bệnh nhân {addonOrder.PatientName}. Được phép lấy mẫu ngay, thanh toán sau.",
                    Type = "TestOrderCreated",
                    ReferenceId = addonOrder.Id
                }, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send additional order notifications for {OrderNumber}", addonOrder.OrderNumber);
        }
    }

    private static TestOrderResponseDto Map(TestOrder o) => Map(o, null);

    private static TestOrderResponseDto Map(TestOrder o, string? invoiceCode) => new()
    {
        Id = o.Id,
        OrderNumber = o.OrderNumber,
        PatientId = o.PatientId,
        AppointmentId = o.AppointmentId,
        PatientName = o.PatientName,
        PatientGender = o.PatientGender,
        PatientAge = o.PatientAge,
        DoctorId = o.DoctorId,
        DoctorName = o.DoctorName,
        Priority = o.Priority == SamplePriority.Normal ? "Routine" : o.Priority == SamplePriority.Stat ? "STAT" : o.Priority.ToString(),
        Status = o.Status.ToString(),
        ClinicalIndication = o.ClinicalIndication,
        Icd10Codes = o.Icd10Codes,
        PaymentDeferred = o.PaymentDeferred,
        PaidAt = o.PaidAt,
        IsAdditional = o.IsAdditional,
        ParentOrderId = o.ParentOrderId,
        InvoiceId = o.InvoiceId,
        InvoiceCode = invoiceCode,
        SpecialInstructions = o.SpecialInstructions,
        ScheduledDate = o.ScheduledDate,
        TotalAmount = o.TotalAmount,
        FastingRequired = o.FastingRequired,
        FastingHours = o.FastingHours,
        CreatedAt = o.CreatedAt,
        CreatedBy = o.CreatedBy,
        Items = o.Items.Select(i => new TestOrderItemDto
        {
            TestCode = i.TestCode,
            TestName = i.TestName,
            Category = i.Category,
            TubeType = i.TubeType,
            TubeColor = i.TubeColor ?? string.Empty,
            VolumeMl = i.VolumeMl,
            TurnaroundTime = i.TurnaroundTime,
            PreparationNotes = i.PreparationNotes,
            Price = i.Price
        }).ToList()
    };
}
