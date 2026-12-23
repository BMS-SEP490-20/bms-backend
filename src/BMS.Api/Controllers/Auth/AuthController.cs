using BMS.Core.Entities;
using BMS.Core.Exceptions;
using System.Security.Claims;
using BMS.Application.DTOs;
using BMS.Application.DTOs.Auth;
using BMS.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MongoDB.Bson;
using MongoDB.Driver;

namespace BMS.Api.Controllers.Auth;

[ApiController]
[Route("api/auth")]
[Route("api/v1/auth")]
[Produces("application/json")]
public sealed class AuthController : ControllerBase
{
    private readonly IAuthService _authService;
    private readonly IOtpService _otpService;
    private readonly ILogger<AuthController> _logger;
    private readonly IConfiguration? _configuration;
    private readonly IMongoDatabase? _database;

    public AuthController(
        IAuthService authService,
        IOtpService otpService,
        ILogger<AuthController> logger,
        IConfiguration? configuration = null,
        IMongoDatabase? database = null)
    {
        _authService = authService;
        _otpService = otpService;
        _logger = logger;
        _configuration = configuration;
        _database = database;
    }

    /// <summary>Public client-safe OAuth configuration so frontend reads Google Client ID from backend (single source of truth).</summary>
    [HttpGet("public-config")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetPublicConfig()
    {
        var rawClientId = (_configuration?["Google:ClientId"]
            ?? Environment.GetEnvironmentVariable("Google__ClientId")
            ?? string.Empty).Trim();

        var googleClientId = string.IsNullOrWhiteSpace(rawClientId)
            || rawClientId.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : rawClientId;

        return Ok(new
        {
            googleClientId,
            googleEnabled = !string.IsNullOrEmpty(googleClientId)
        });
    }

    [HttpGet("demo-patients")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDemoPatients(CancellationToken ct = default)
    {
        if (_database == null)
        {
            return Ok(new { success = true, data = Array.Empty<object>() });
        }

        static string Str(BsonDocument d, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (d.TryGetValue(k, out var v) && !v.IsBsonNull)
                {
                    if (v.IsString && !string.IsNullOrWhiteSpace(v.AsString)) return v.AsString.Trim();
                    if (v.IsObjectId) return v.AsObjectId.ToString();
                }
            }
            return string.Empty;
        }

        static int? IntVal(BsonDocument d, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (d.TryGetValue(k, out var v) && !v.IsBsonNull)
                {
                    if (v.IsInt32) return v.AsInt32;
                    if (v.IsInt64) return (int)v.AsInt64;
                    if (v.IsString && int.TryParse(v.AsString, out var n)) return n;
                }
            }
            return null;
        }

        static bool BoolVal(BsonDocument d, bool fallback, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (d.TryGetValue(k, out var v) && v.IsBoolean) return v.AsBoolean;
            }
            return fallback;
        }

        var staffPrefixes = new[] { "admin_", "manager_", "dr_", "tech_", "lab_", "labhead_", "recep_", "nurse_", "cashier_", "wh_" };
        var staffRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Admin", "Doctor", "Lab", "Receptionist", "Manager" };

        var col = _database.GetCollection<BsonDocument>("accounts");
        var docs = await col.Find(Builders<BsonDocument>.Filter.Empty).ToListAsync(ct);

        var items = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in docs)
        {
            if (BoolVal(d, false, "isDeleted", "IsDeleted")) continue;
            if (!BoolVal(d, true, "isActive", "IsActive")) continue;
            var status = IntVal(d, "status", "Status");
            if (status == (int)UserStatus.PendingActivation) continue;

            var roleId = IntVal(d, "roleId", "RoleId");
            var roleStr = Str(d, "role", "Role");
            if (!string.IsNullOrEmpty(roleStr) && staffRoles.Contains(roleStr)) continue;
            var isPatient = roleId == (int)UserRole.Patient
                || (!roleId.HasValue && roleStr.Equals("Patient", StringComparison.OrdinalIgnoreCase));
            if (!isPatient) continue;

            var username = Str(d, "username", "Username");
            var email = Str(d, "email", "Email");
            var loginKey = !string.IsNullOrEmpty(username) ? username : email;
            if (string.IsNullOrEmpty(loginKey)) continue;
            if (staffPrefixes.Any(p => loginKey.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            if (!seen.Add(loginKey)) continue;

            var fullName = Str(d, "fullName", "FullName", "full_name");
            var patientCode = Str(d, "patientCode", "PatientCode", "patient_code");
            var id = Str(d, "_id");

            items.Add(new
            {
                id,
                username = loginKey,
                fullName = string.IsNullOrEmpty(fullName) ? loginKey : fullName,
                email,
                patientCode
            });
        }

        var ordered = items
            .OrderByDescending(x => string.Equals((string)x.GetType().GetProperty("username")!.GetValue(x)!, "patient_tranvanan", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => (string)x.GetType().GetProperty("fullName")!.GetValue(x)!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Ok(new { success = true, data = ordered });
    }

    /// <summary>Đăng nhập bằng username/email và mật khẩu.</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest request,
        CancellationToken ct)
    {
        try
        {
            if (request == null || string.IsNullOrWhiteSpace(request.UsernameOrEmail) || string.IsNullOrEmpty(request.Password))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Vui lòng nhập đầy đủ tên đăng nhập hoặc email và mật khẩu.",
                    title = "Thông tin không đầy đủ.",
                    code = "VALIDATION_ERROR"
                });
            }

            var result = await _authService.AuthenticateAsync(
                request,
                GetClient(),
                ct);

            if (!result.Success)
            {
                return StatusCode(result.StatusCode, new
                {
                    success = false,
                    message = result.ErrorMessage ?? "Tên đăng nhập hoặc mật khẩu không chính xác. Vui lòng thử lại!",
                    title = result.ErrorMessage ?? "Tên đăng nhập hoặc mật khẩu không chính xác. Vui lòng thử lại!",
                    code = result.ErrorCode ?? "INVALID_CREDENTIALS",
                    retryAfterMinutes = result.RetryAfterMinutes
                });
            }

            return Ok(result.Response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during login for {Username}", request?.UsernameOrEmail);
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Hệ thống gặp sự cố trong quá trình xử lý đăng nhập. Vui lòng thử lại sau.",
                title = "Lỗi hệ thống.",
                code = "INTERNAL_ERROR"
            });
        }
    }

    /// <summary>Đăng nhập hoặc đăng ký tự động bằng Google OAuth 2.0 ID Token.</summary>
    [HttpPost("google")]
    [HttpPost("oauth/google")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GoogleLogin(
        [FromBody] GoogleAuthRequestDto request,
        CancellationToken ct)
    {
        try
        {
            if (request == null || string.IsNullOrWhiteSpace(request.IdToken))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Vui lòng cung cấp mã xác thực Google hợp lệ (ID Token).",
                    title = "Thiếu mã xác thực Google.",
                    code = "VALIDATION_ERROR"
                });
            }

            var result = await _authService.GoogleLoginAsync(
                request,
                GetClient(),
                ct);

            if (!result.Success)
            {
                return StatusCode(result.StatusCode, new
                {
                    success = false,
                    message = result.ErrorMessage ?? "Xác thực Google thất bại. Vui lòng thử lại!",
                    title = result.ErrorMessage ?? "Xác thực Google thất bại.",
                    code = result.ErrorCode ?? "GOOGLE_AUTH_FAILED"
                });
            }

            return Ok(result.Response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during Google login.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Hệ thống gặp sự cố trong quá trình xác thực với Google. Vui lòng thử lại sau.",
                title = "Lỗi xác thực Google.",
                code = "INTERNAL_ERROR"
            });
        }
    }

    [HttpPost("refresh")]
    [HttpPost("refresh-token")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Refresh(
        [FromBody] RefreshTokenRequest request,
        CancellationToken ct)
    {
        try
        {
            var result = await _authService.RefreshAsync(
                request.RefreshToken,
                GetClient(),
                ct);

            return Ok(result);
        }
        catch (InvalidRefreshTokenException ex)
        {
            return Unauthorized(new
            {
                success = false,
                message = "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.",
                title = "Phiên làm việc hết hạn.",
                code = ex.Code ?? "INVALID_REFRESH_TOKEN"
            });
        }
        catch (AuthException ex)
        {
            return StatusCode(ex.StatusCode, new
            {
                success = false,
                message = ex.Message,
                title = ex.Message,
                code = ex.Code
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing token");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Không thể làm mới phiên đăng nhập.",
                title = "Lỗi làm mới token.",
                code = "INTERNAL_ERROR"
            });
        }
    }

    [HttpPost("logout")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(
        [FromBody] LogoutRequest? request,
        CancellationToken ct)
    {
        await _authService.LogoutAsync(
            CurrentUserId,
            request?.RefreshToken,
            ct);

        return NoContent();
    }

    [HttpPost("logout-all")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> LogoutAll(CancellationToken ct)
    {
        await _authService.LogoutAllAsync(CurrentUserId, ct);

        return NoContent();
    }

    [HttpGet("check-email")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> CheckEmailAvailability([FromQuery] string? email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return BadRequest(new { success = false, available = false, exists = false, message = "Vui lòng nhập email." });
        }

        var exists = await _authService.IsEmailRegisteredAsync(email, ct);
        return Ok(new
        {
            success = true,
            available = !exists,
            exists,
            message = exists ? "Email này đã được sử dụng trong hệ thống." : string.Empty
        });
    }

    /// <summary>
    /// Kiểm tra trùng lặp Email, SĐT và CCCD (12 số) ngay ở Bước 1 đăng ký, đồng thời phát hiện hồ sơ khách vãng lai chưa liên kết tài khoản.
    /// </summary>
    [HttpGet("check-availability")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> CheckRegistrationAvailability(
        [FromQuery] string? email,
        [FromQuery] string? phoneNumber,
        [FromQuery] string? identityCard,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(phoneNumber) && string.IsNullOrWhiteSpace(identityCard))
        {
            return BadRequest(new
            {
                success = false,
                available = false,
                message = "Vui lòng cung cấp ít nhất một thông tin (Email, SĐT hoặc CCCD) để kiểm tra."
            });
        }

        var result = await _authService.CheckRegistrationAvailabilityAsync(email, phoneNumber, identityCard, ct);
        return Ok(result);
    }

    [HttpPost("register")]
    [AllowAnonymous]
    public async Task<IActionResult> Register(
        [FromBody] RegisterRequestDto request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new
            {
                success = false,
                message = "Dữ liệu không hợp lệ.",
                errors = ModelState
            });
        }

        var result = await _authService.RegisterAsync(request);

        if (!result.Success)
        {
            return Conflict(result);
        }

        return StatusCode(StatusCodes.Status201Created, result);
    }

    [HttpPost("verify-otp")]
    [AllowAnonymous]
    public async Task<IActionResult> VerifyAccountOtp(
        [FromBody] VerifyOtpDto request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new
            {
                success = false,
                message = "Dữ liệu OTP không hợp lệ."
            });
        }

        var result = await _authService.VerifyOtpAsync(request);

        if (!result.Success)
        {
            if (result.ErrorCode == "PATIENT_IDENTITY_CONFLICT")
            {
                return StatusCode(StatusCodes.Status409Conflict, result);
            }
            return BadRequest(result);
        }

        return Ok(result);
    }

    [HttpPost("otp/send")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(SendOtpResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SendOtpResponseDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(SendOtpResponseDto), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> SendOtp(
        [FromBody] SendOtpRequestDto request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new SendOtpResponseDto
            {
                Success = false,
                Message = "Invalid OTP dispatch request payload."
            });
        }

        var clientIp =
            HttpContext.Request.Headers["X-Forwarded-For"].FirstOrDefault()
            ?? HttpContext.Connection.RemoteIpAddress?.ToString()
            ?? "Unknown-IP";

        _logger.LogInformation(
            "Processing OTP dispatch for {Destination}, purpose {Purpose}, IP {ClientIp}",
            request.Destination,
            request.Purpose,
            clientIp);

        var result = await _otpService.SendOtpAsync(
            request,
            clientIp,
            ct);

        if (result.IsRateLimited)
        {
            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                result);
        }

        if (!result.Success)
        {
            return BadRequest(result);
        }

        return Ok(result);
    }

    [HttpPost("otp/verify")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(VerifyOtpResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(VerifyOtpResponseDto), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> VerifyOtp(
        [FromBody] VerifyOtpRequestDto request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new VerifyOtpResponseDto
            {
                Success = false,
                Message = "Verification code must consist of exactly 6 numeric digits."
            });
        }

        var result = await _otpService.VerifyOtpAsync(request, ct);

        if (!result.Success)
        {
            return BadRequest(result);
        }

        return Ok(result);
    }

    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType(typeof(UserInfoDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<UserInfoDto>> Me(CancellationToken ct)
    {
        var result = await _authService.GetProfileAsync(
            CurrentUserId,
            ct);

        return Ok(result);
    }

    private string CurrentUserId =>
        User.FindFirstValue("sub")
        ?? throw new UnauthorizedAccessException();

    private ClientContext GetClient()
    {
        var userAgent = Request.Headers.UserAgent.ToString();

        if (userAgent.Length > 256)
        {
            userAgent = userAgent[..256];
        }

        return new ClientContext(
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            userAgent);
    }
}
