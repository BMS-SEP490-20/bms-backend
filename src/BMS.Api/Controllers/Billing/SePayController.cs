using System.Security.Claims;
using BMS.Application.DTOs.Billing;
using BMS.Application.Services;
using BMS.Core.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BMS.Api.Controllers.Billing;

/// <summary>SePay bank-transfer checkout and incoming-payment webhook.</summary>
[ApiController]
[Route("api/payments/sepay")]
[Route("api/v1/payments/sepay")]
public sealed class SePayController(SePayPaymentService sePay) : ControllerBase
{
    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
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

    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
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

    [Authorize(Roles = RoleSets.ReceptionOrPatient + "," + RoleNames.Manager + "," + RoleNames.Admin)]
    [HttpPost("simulate/{appointmentId}")]
    public async Task<IActionResult> SimulateSuccess(string appointmentId, CancellationToken ct)
    {
        var isPatient = User.IsInRole(RoleNames.Patient);
        if (!sePay.CanSimulate(isPatient))
            return Forbid();

        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var success = await sePay.SimulatePaymentSuccessAsync(appointmentId, userId, isPatient, ct);
        if (!success)
            return BadRequest(new { success = false, message = "Không thể mô phỏng thanh toán cho lịch hẹn này." });

        return Ok(new { success = true, message = "Đã xác nhận thanh toán thành công (Mô phỏng Demo)." });
    }

    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
    [HttpGet("pending-orders")]
    public async Task<IActionResult> PendingOrders(CancellationToken ct)
    {
        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var list = await sePay.GetPatientAdditionalOrdersAsync(userId, onlyPending: true, ct);
        return Ok(new { success = true, total = list.Count, data = list });
    }

    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
    [HttpGet("my-addon-orders")]
    public async Task<IActionResult> MyAddonOrders(CancellationToken ct)
    {
        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var list = await sePay.GetPatientAdditionalOrdersAsync(userId, onlyPending: false, ct);
        return Ok(new { success = true, total = list.Count, data = list });
    }

    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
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

    [Authorize(Roles = RoleSets.ReceptionOrPatient)]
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

    [Authorize(Roles = RoleSets.ReceptionOrPatient + "," + RoleNames.Manager + "," + RoleNames.Admin)]
    [HttpPost("order-simulate/{orderId}")]
    public async Task<IActionResult> SimulateOrderSuccess(string orderId, CancellationToken ct)
    {
        var isPatient = User.IsInRole(RoleNames.Patient);
        if (!sePay.CanSimulate(isPatient))
            return Forbid();

        var userId = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        var success = await sePay.SimulateOrderPaymentSuccessAsync(orderId, userId, isPatient, ct);
        if (!success)
            return BadRequest(new { success = false, message = "Không thể mô phỏng thanh toán cho chỉ định này." });

        return Ok(new { success = true, message = "Đã xác nhận thanh toán chỉ định bổ sung thành công (Mô phỏng Demo)." });
    }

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
