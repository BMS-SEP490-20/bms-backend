using System.Security.Claims;
using BMS.Application.DTOs.Billing;
using BMS.Application.Services;
using BMS.Core.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BMS.Api.Controllers.Billing;

/// <summary>
/// Exposes SePay VietQR bank-transfer checkout, payment status polling, demo simulation,
/// additional test-order billing, and incoming webhook endpoints (UC24, UC37, UC87).
/// </summary>
/// <param name="sePay">Application service orchestrating SePay QR generation and payment reconciliation.</param>
[ApiController]
[Route("api/payments/sepay")]
[Route("api/v1/payments/sepay")]
public sealed class SePayController(SePayPaymentService sePay) : ControllerBase
{
    /// <summary>
    /// Retrieves VietQR transfer instructions and current payment status for a booked appointment.
    /// </summary>
    /// <param name="appointmentId">Appointment identifier or appointment code to check out.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns>
    /// <c>200 OK</c> with <see cref="SePayCheckoutDto"/>; <c>503</c> if SePay bank settings are missing;
    /// <c>404</c> if the appointment is not found or unauthorized; <c>400</c> if the payable amount is non-positive.
    /// </returns>
    [Authorize(Roles = RoleSets.ReceptionOrPatient + "," + RoleNames.Manager + "," + RoleNames.Admin)]
    [HttpGet("checkout/{appointmentId}")]
    public async Task<IActionResult> Checkout(string appointmentId, CancellationToken ct)
    {
        if (!sePay.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                success = false,
                message = "SePay chưa được cấu hình số tài khoản và mã ngân hàng trên máy chủ."
            });
        }

        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var checkout = await sePay.GetCheckoutAsync(appointmentId, userId, User.IsInRole(RoleNames.Patient), ct);
        if (checkout == null)
            return NotFound(new { success = false, message = "Không tìm thấy lịch hẹn." });
        if (checkout.Amount <= 0)
            return BadRequest(new { success = false, message = "Không xác định được số tiền của gói xét nghiệm." });

        return Ok(new { success = true, data = checkout });
    }

    /// <summary>
    /// Polls the lightweight payment settlement status of an appointment during active QR checkout.
    /// </summary>
    /// <param name="appointmentId">Appointment identifier or code being polled.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> containing appointment status and <c>Paid</c> flag, or <c>404 Not Found</c>.</returns>
    [Authorize(Roles = RoleSets.ReceptionOrPatient + "," + RoleNames.Manager + "," + RoleNames.Admin)]
    [HttpGet("status/{appointmentId}")]
    public async Task<IActionResult> Status(string appointmentId, CancellationToken ct)
    {
        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var checkout = await sePay.GetCheckoutAsync(appointmentId, userId, User.IsInRole(RoleNames.Patient), ct);
        if (checkout == null)
            return NotFound(new { success = false, message = "Không tìm thấy lịch hẹn." });

        return Ok(new
        {
            success = true,
            data = new
            {
                checkout.AppointmentId,
                checkout.AppointmentCode,
                checkout.Status,
                checkout.Paid
            }
        });
    }

    /// <summary>
    /// Simulates a successful SePay payment callback for an appointment in non-production/demo environments.
    /// </summary>
    /// <param name="appointmentId">Target appointment identifier.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> on simulated confirmation, <c>403 Forbid</c> if simulation is disabled, or <c>400 Bad Request</c>.</returns>
    [Authorize(Roles = RoleSets.ReceptionOrManager + "," + RoleNames.Admin)]
    [HttpPost("simulate/{appointmentId}")]
    public async Task<IActionResult> SimulateSuccess(string appointmentId, CancellationToken ct)
    {
        var isPatient = User.IsInRole(RoleNames.Patient);
        if (!sePay.CanSimulate(isPatient))
            return Forbid();

        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var success = await sePay.SimulatePaymentSuccessAsync(appointmentId, userId, isPatient, ct);
        if (!success)
            return BadRequest(new { success = false, message = "Không thể xác nhận thanh toán cho lịch hẹn này." });

        return Ok(new { success = true, message = "Đã xác nhận thu tiền thành công tại quầy." });
    }

    /// <summary>
    /// Lists unpaid doctor-ordered additional test orders awaiting settlement for the authenticated patient.
    /// </summary>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> with the list and total count of pending additional orders.</returns>
    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
    [HttpGet("pending-orders")]
    public async Task<IActionResult> PendingOrders(CancellationToken ct)
    {
        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var list = await sePay.GetPatientAdditionalOrdersAsync(userId, onlyPending: true, ct, User.IsInRole(RoleNames.Patient));
        return Ok(new { success = true, total = list.Count, data = list });
    }

    /// <summary>
    /// Lists all doctor-ordered additional test orders (both pending and paid) for the authenticated patient.
    /// </summary>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> with the full list and count of additional orders.</returns>
    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
    [HttpGet("my-addon-orders")]
    public async Task<IActionResult> MyAddonOrders(CancellationToken ct)
    {
        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var list = await sePay.GetPatientAdditionalOrdersAsync(userId, onlyPending: false, ct, User.IsInRole(RoleNames.Patient));
        return Ok(new { success = true, total = list.Count, data = list });
    }

    /// <summary>
    /// Retrieves VietQR bank-transfer checkout instructions for a doctor-prescribed additional test order.
    /// </summary>
    /// <param name="orderId">Additional test order identifier or order number.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns>
    /// <c>200 OK</c> with <see cref="SePayOrderCheckoutDto"/>; <c>503</c> if SePay is unconfigured;
    /// <c>404</c> if not found; <c>400</c> if amount is invalid.
    /// </returns>
    [Authorize(Roles = RoleSets.ReceptionOrPatient + "," + RoleNames.Manager + "," + RoleNames.Admin)]
    [HttpGet("order-checkout/{orderId}")]
    public async Task<IActionResult> OrderCheckout(string orderId, CancellationToken ct)
    {
        if (!sePay.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                success = false,
                message = "SePay chưa được cấu hình số tài khoản và mã ngân hàng trên máy chủ."
            });
        }

        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var checkout = await sePay.GetOrderCheckoutAsync(orderId, userId, User.IsInRole(RoleNames.Patient), ct);
        if (checkout == null)
            return NotFound(new { success = false, message = "Không tìm thấy phiếu chỉ định xét nghiệm." });
        if (checkout.Amount <= 0)
            return BadRequest(new { success = false, message = "Không xác định được số tiền của chỉ định bổ sung." });

        return Ok(new { success = true, data = checkout });
    }

    /// <summary>
    /// Polls the settlement status of an additional test order so the UI can transition immediately once paid.
    /// </summary>
    /// <param name="orderId">Additional test order identifier or order number.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> with payment status metadata, or <c>404 Not Found</c>.</returns>
    [Authorize(Roles = RoleSets.ReceptionOrPatient + "," + RoleNames.Manager + "," + RoleNames.Admin)]
    [HttpGet("order-status/{orderId}")]
    public async Task<IActionResult> OrderStatus(string orderId, CancellationToken ct)
    {
        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var checkout = await sePay.GetOrderCheckoutAsync(orderId, userId, User.IsInRole(RoleNames.Patient), ct);
        if (checkout == null)
            return NotFound(new { success = false, message = "Không tìm thấy phiếu chỉ định xét nghiệm." });

        return Ok(new
        {
            success = true,
            data = new
            {
                checkout.OrderId,
                checkout.OrderNumber,
                checkout.AppointmentId,
                checkout.AppointmentCode,
                checkout.Status,
                checkout.Paid,
                checkout.PaidAt,
                checkout.TransactionId
            }
        });
    }

    /// <summary>
    /// Simulates SePay payment confirmation for an additional test order and forwards it to the lab queue.
    /// </summary>
    /// <param name="orderId">Additional test order identifier.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> when confirmed, <c>403 Forbid</c> if simulation is restricted, or <c>400 Bad Request</c>.</returns>
    [Authorize(Roles = RoleSets.ReceptionOrManager + "," + RoleNames.Admin)]
    [HttpPost("order-simulate/{orderId}")]
    public async Task<IActionResult> SimulateOrderSuccess(string orderId, CancellationToken ct)
    {
        var isPatient = User.IsInRole(RoleNames.Patient);
        if (!sePay.CanSimulate(isPatient))
            return Forbid();

        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var success = await sePay.SimulateOrderPaymentSuccessAsync(orderId, userId, isPatient, ct);
        if (!success)
            return BadRequest(new { success = false, message = "Không thể xác nhận thanh toán cho chỉ định này." });

        return Ok(new { success = true, message = "Đã xác nhận thu tiền chỉ định bổ sung thành công tại quầy." });
    }

    /// <summary>
    /// Receives asynchronous bank-transfer notifications from SePay and reconciles matching appointments or orders.
    /// </summary>
    /// <remarks>
    /// Authenticated via the shared <c>Authorization: Apikey &lt;key&gt;</c> header rather than user JWTs.
    /// </remarks>
    /// <param name="payload">Incoming SePay transaction webhook payload.</param>
    /// <param name="ct">Cancellation token propagated from the HTTP request.</param>
    /// <returns><c>200 OK</c> once processed, or <c>401 Unauthorized</c> if the API key header does not match.</returns>
    [AllowAnonymous]
    [HttpPost("webhook")]
    public async Task<IActionResult> Webhook([FromBody] SePayWebhookPayload payload, CancellationToken ct)
    {
        if (!sePay.ApiKeyMatches(Request.Headers.Authorization.ToString()))
            return Unauthorized(new { success = false });

        await sePay.HandleWebhookAsync(payload, ct);
        return Ok(new { success = true });
    }
}
