using BMS.Api.Authorization;
using Microsoft.AspNetCore.Authorization;
using BMS.Core.Constants;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using BMS.Application.DTOs.Users;
using BMS.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;

namespace BMS.Api.Controllers.Users;

/// <summary>
/// Controller managing clinical and administrative user profile and account operations (UC08, UC14).
/// Connects directly to MongoDB 'accounts' collection for complete, non-mocked data persistence.
/// </summary>
[ApiController]
[Route("api/v1/users")]
[Route("api/users")]
[Produces("application/json")]

[Authorize]
public class UsersController : ControllerBase
{
    private readonly IUserService _userService;
    private readonly IMongoDatabase _database;
    private readonly ILogger<UsersController> _logger;
    private readonly BMS.Infrastructure.Data.BmsDbContext? _bmsDbContext;

    public UsersController(
        IUserService userService,
        IMongoDatabase database,
        ILogger<UsersController> logger,
        BMS.Infrastructure.Data.BmsDbContext? bmsDbContext = null)
    {
        _userService = userService;
        _database = database;
        _logger = logger;
        _bmsDbContext = bmsDbContext;
    }

    /// <summary>
    /// Validates that a supplied date of birth is not today/future and satisfies the 18–130 age requirement.
    /// </summary>
    private static string? ValidateAdultDateOfBirth(string? rawDob)
    {
        if (string.IsNullOrWhiteSpace(rawDob)) return null;
        if (!DateTime.TryParse(rawDob.Trim(), out var parsed))
        {
            return "Ngày sinh không hợp lệ.";
        }
        var dobDate = parsed.Date;
        var today = DateTime.UtcNow.Date;
        if (dobDate >= today)
        {
            return "Ngày sinh không được ở ngày hiện tại hoặc tương lai.";
        }
        if (dobDate > today.AddYears(-18))
        {
            return "Chủ tài khoản / nhân sự phải đủ từ 18 tuổi trở lên tính đến hiện tại.";
        }
        if (dobDate.Year < 1900 || dobDate < today.AddYears(-130))
        {
            return "Ngày sinh không hợp lệ (tuổi tối đa 130 năm).";
        }
        return null;
    }

    private IMongoCollection<BsonDocument> AccountsCollection =>
        _database.GetCollection<BsonDocument>("accounts");

    /// <summary>
    /// Retrieves personal profile of currently authenticated user (UC08).
    /// </summary>
    [Authorize(Roles = RoleSets.AnyRole)]
    [HttpGet("me")]
    [ProducesResponseType(typeof(ApiResponse<UserProfileResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCurrentUserProfile(CancellationToken ct = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub")
            ?? User.FindFirstValue("uid");

        if (string.IsNullOrEmpty(userId))
        {
            var demoHeader = Request.Headers["X-Demo-User"].FirstOrDefault();
            if (!string.IsNullOrEmpty(demoHeader))
            {
                var demoProfile = await _userService.EnsureDefaultUserProfileAsync(ct);
                return Ok(ApiResponse<UserProfileResponseDto>.Ok(demoProfile, "Retrieved demo profile successfully."));
            }

            return Unauthorized(ApiResponse<object>.Fail(
                "Authentication required. Please provide a valid Bearer token.",
                "MSG-ERR-AUTH-INVALID"));
        }

        _logger.LogInformation("[BMS Users API] Querying profile for authenticated user {UserId}", userId);
        var profile = await _userService.GetProfileByIdAsync(userId, ct);

        if (profile == null)
        {
            return NotFound(ApiResponse<object>.Fail("User profile not found.", "MSG-ERR-USER-NOT-FOUND"));
        }

        return Ok(ApiResponse<UserProfileResponseDto>.Ok(profile, "Profile retrieved successfully."));
    }

    /// <summary>
    /// Convenience endpoint seeding and retrieving default clinical patient profile for development and UI testing.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpGet("demo")]
    [ProducesResponseType(typeof(ApiResponse<UserProfileResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDemoProfile(CancellationToken ct = default)
    {
        var profile = await _userService.EnsureDefaultUserProfileAsync(ct);
        return Ok(ApiResponse<UserProfileResponseDto>.Ok(profile, "Demo profile loaded successfully."));
    }

    /// <summary>
    /// UC14 - Master User & Employee Accounts Retrieval directly from MongoDB 'accounts'.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpGet]
    public async Task<IActionResult> GetAllUsers(
        [FromQuery] string? search = null,
        [FromQuery] int? roleId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var filterBuilder = Builders<BsonDocument>.Filter;
        var filter = filterBuilder.Ne("isDeleted", true);

        if (roleId.HasValue && roleId.Value > 0)
        {
            filter &= filterBuilder.Or(
                filterBuilder.Eq("RoleId", roleId.Value),
                filterBuilder.Eq("roleId", roleId.Value)
            );
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var regex = new BsonRegularExpression(Regex.Escape(search.Trim()), "i");
            filter &= filterBuilder.Or(
                filterBuilder.Regex("Username", regex),
                filterBuilder.Regex("username", regex),
                filterBuilder.Regex("FullName", regex),
                filterBuilder.Regex("fullName", regex),
                filterBuilder.Regex("Email", regex),
                filterBuilder.Regex("email", regex),
                filterBuilder.Regex("PhoneNumber", regex),
                filterBuilder.Regex("phoneNumber", regex)
            );
        }

        var total = await AccountsCollection.CountDocumentsAsync(filter, cancellationToken: ct);
        var docs = await AccountsCollection.Find(filter)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(ct);

        var users = docs.Select(doc => MapBsonToUserDto(doc)).ToList();

        return Ok(new
        {
            success = true,
            total,
            page,
            pageSize,
            data = users
        });
    }

    /// <summary>
    /// UC14 - Retrieves a single user account by identifier.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpGet("{id}")]
    public async Task<IActionResult> GetUserById(string id, CancellationToken ct = default)
    {
        FilterDefinition<BsonDocument> filter;
        if (ObjectId.TryParse(id, out var objId))
        {
            filter = Builders<BsonDocument>.Filter.Eq("_id", objId);
        }
        else
        {
            filter = Builders<BsonDocument>.Filter.Eq("_id", id);
        }

        var doc = await AccountsCollection.Find(filter).FirstOrDefaultAsync(ct);
        if (doc == null)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        int targetRoleId = GetIntSafe(doc, 0, "roleId", "RoleId");
        if (targetRoleId == (int)BMS.Core.Entities.UserRole.Patient || targetRoleId == BMS.Core.Entities.User.LegacyPatientRoleId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                message = "Hồ sơ thông tin bệnh nhân được bảo mật — chỉ Bác sĩ mới được phép mở xem."
            });
        }

        return Ok(new { success = true, data = MapBsonToUserDto(doc) });
    }

    /// <summary>
    /// UC14 - Creates a new employee or user account in MongoDB 'accounts'.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpPost]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserAccountDto request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.FullName))
        {
            return BadRequest(new { success = false, message = "Username and FullName are required." });
        }

        if (RoleNames.FromRoleId(request.RoleId) is null)
        {
            return BadRequest(new { success = false, message = "RoleId phải từ 1 đến 6." });
        }

        var dobError = ValidateAdultDateOfBirth(request.DateOfBirth);
        if (dobError != null)
        {
            return BadRequest(new { success = false, message = dobError });
        }

        var fb = Builders<BsonDocument>.Filter;
        var dupOr = new List<FilterDefinition<BsonDocument>>
        {
            fb.Eq("username", request.Username.Trim()),
            fb.Eq("Username", request.Username.Trim())
        };
        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            dupOr.Add(fb.Eq("email", request.Email.Trim()));
            dupOr.Add(fb.Eq("Email", request.Email.Trim()));
        }

        var existing = await AccountsCollection.Find(
            fb.And(fb.Ne("isDeleted", true), fb.Or(dupOr))
        ).FirstOrDefaultAsync(ct);

        if (existing != null)
        {
            return Conflict(new { success = false, message = "Username or email already exists." });
        }

        var salt = BCrypt.Net.BCrypt.GenerateSalt();
        var rawPassword = string.IsNullOrWhiteSpace(request.Password) ? "Admin@123" : request.Password;
        var hash = BCrypt.Net.BCrypt.HashPassword(rawPassword, salt);
        var newId = ObjectId.GenerateNewId();
        var now = DateTime.UtcNow;

        var newDoc = new BsonDocument
        {
            { "_id", newId },
            { "Username", request.Username.Trim() },
            { "username", request.Username.Trim() },
            { "Email", request.Email?.Trim() ?? "" },
            { "email", request.Email?.Trim() ?? "" },
            { "FullName", request.FullName.Trim() },
            { "fullName", request.FullName.Trim() },
            { "PhoneNumber", request.PhoneNumber?.Trim() ?? "" },
            { "phoneNumber", request.PhoneNumber?.Trim() ?? "" },
            { "RoleId", request.RoleId },
            { "roleId", request.RoleId },
            { "Role", RoleNames.FromRoleId(request.RoleId) ?? "Patient" },
            { "role", RoleNames.FromRoleId(request.RoleId) ?? "Patient" },
            { "Status", request.IsActive == false ? 0 : 1 },
            { "status", request.IsActive == false ? 0 : 1 },
            { "isActive", request.IsActive != false },
            { "isDeleted", false },
            { "employeeCode", request.EmployeeCode?.Trim() ?? "" },
            { "identityCardNumber", request.IdentityCardNumber?.Trim() ?? "" },
            { "gender", request.Gender?.Trim() ?? "" },
            { "dateOfBirth", request.DateOfBirth?.Trim() ?? "" },
            { "licenseNumber", request.LicenseNumber?.Trim() ?? "" },
            { "licenseIssuedBy", request.LicenseIssuedBy?.Trim() ?? "" },
            { "licenseExpiryDate", request.LicenseExpiryDate?.Trim() ?? "" },
            { "qualification", request.Qualification?.Trim() ?? "" },
            { "specialty", request.Specialty?.Trim() ?? "" },
            { "department", request.Department?.Trim() ?? "" },
            { "assignedRoom", request.AssignedRoom?.Trim() ?? "" },
            { "biosafetyLevel", request.BiosafetyLevel?.Trim() ?? "" },
            { "digitalSignatureCode", request.DigitalSignatureCode?.Trim() ?? "" },
            { "CreatedAt", now },
            { "createdAt", now },
            { "passwordHash", hash },
            { "Password", hash }
        };

        await AccountsCollection.InsertOneAsync(newDoc, cancellationToken: ct);

        if (request.RoleId == (int)BMS.Core.Entities.UserRole.Lab)
        {
            await SyncLabUserProfileAsync(newId, request.FullName.Trim(), request.Qualification, request.AssignedRoom, ct);
        }

        return StatusCode(StatusCodes.Status201Created, new
        {
            success = true,
            message = "Account created successfully.",
            data = MapBsonToUserDto(newDoc)
        });
    }

    /// <summary>
    /// UC14 - Updates an existing user account in MongoDB.
    /// </summary>
    [Authorize(Roles = RoleSets.AnyRole)]
    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateUser(string id, [FromBody] UpdateUserAccountDto request, CancellationToken ct = default)
    {
        var isAdmin = User.IsInRole(RoleNames.Admin);
        if (!isAdmin && !this.IsSelf(id))
            return StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "Bạn không có quyền thao tác trên tài khoản khác hoặc tài khoản Quản trị viên hệ thống (Admin)." });
        if (!isAdmin && (request.RoleId != 0 || request.IsActive.HasValue))
            return StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "Chỉ Admin được đổi vai trò hoặc trạng thái tài khoản." });
        if (request.RoleId != 0 && RoleNames.FromRoleId(request.RoleId) is null)
            return BadRequest(new { success = false, message = "RoleId phải từ 1 đến 6." });

        var dobUpdateError = ValidateAdultDateOfBirth(request.DateOfBirth);
        if (dobUpdateError != null)
            return BadRequest(new { success = false, message = dobUpdateError });
        FilterDefinition<BsonDocument> filter = ObjectId.TryParse(id, out var objId)
            ? Builders<BsonDocument>.Filter.Eq("_id", objId)
            : Builders<BsonDocument>.Filter.Eq("_id", id);

        var existingDoc = await AccountsCollection.Find(filter).FirstOrDefaultAsync(ct);
        if (existingDoc == null)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        int existingRoleId = GetIntSafe(existingDoc, 0, "roleId", "RoleId");
        if (!isAdmin && existingRoleId == (int)BMS.Core.Entities.UserRole.Admin)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "Quản lý và các vai trò khác không có quyền thao tác trên tài khoản Quản trị viên hệ thống (Admin)." });
        }

        if (existingRoleId == (int)BMS.Core.Entities.UserRole.Admin)
        {
            bool demoting = request.RoleId > 0 && request.RoleId != (int)BMS.Core.Entities.UserRole.Admin;
            bool deactivating = request.IsActive == false;
            if ((demoting || deactivating) && this.IsSelf(id))
            {
                return BadRequest(new { success = false, message = "Không thể tự hạ quyền hoặc tự khóa tài khoản Quản trị viên đang đăng nhập." });
            }
            if ((demoting || deactivating) && await CountOtherActiveAdminsAsync(id, ct) == 0)
            {
                return BadRequest(new { success = false, message = "Không thể hạ quyền hoặc khóa tài khoản Quản trị viên hoạt động duy nhất của hệ thống." });
            }
        }

        var updateDef = Builders<BsonDocument>.Update
            .Set("FullName", request.FullName?.Trim() ?? "")
            .Set("fullName", request.FullName?.Trim() ?? "")
            .Set("Email", request.Email?.Trim() ?? "")
            .Set("email", request.Email?.Trim() ?? "")
            .Set("PhoneNumber", request.PhoneNumber?.Trim() ?? "")
            .Set("phoneNumber", request.PhoneNumber?.Trim() ?? "");

        if (request.EmployeeCode != null) updateDef = updateDef.Set("employeeCode", request.EmployeeCode.Trim());
        if (request.IdentityCardNumber != null) updateDef = updateDef.Set("identityCardNumber", request.IdentityCardNumber.Trim());
        if (request.Gender != null) updateDef = updateDef.Set("gender", request.Gender.Trim());
        if (request.DateOfBirth != null) updateDef = updateDef.Set("dateOfBirth", request.DateOfBirth.Trim());
        if (request.LicenseNumber != null) updateDef = updateDef.Set("licenseNumber", request.LicenseNumber.Trim());
        if (request.LicenseIssuedBy != null) updateDef = updateDef.Set("licenseIssuedBy", request.LicenseIssuedBy.Trim());
        if (request.LicenseExpiryDate != null) updateDef = updateDef.Set("licenseExpiryDate", request.LicenseExpiryDate.Trim());
        if (request.Qualification != null) updateDef = updateDef.Set("qualification", request.Qualification.Trim());
        if (request.Specialty != null) updateDef = updateDef.Set("specialty", request.Specialty.Trim());
        if (request.Department != null) updateDef = updateDef.Set("department", request.Department.Trim());
        if (request.AssignedRoom != null) updateDef = updateDef.Set("assignedRoom", request.AssignedRoom.Trim());
        if (request.BiosafetyLevel != null) updateDef = updateDef.Set("biosafetyLevel", request.BiosafetyLevel.Trim());
        if (request.DigitalSignatureCode != null) updateDef = updateDef.Set("digitalSignatureCode", request.DigitalSignatureCode.Trim());

        if (request.RoleId > 0)
        {
            var roleName = RoleNames.FromRoleId(request.RoleId) ?? "Patient";
            updateDef = updateDef
                .Set("RoleId", request.RoleId)
                .Set("roleId", request.RoleId)
                .Set("Role", roleName)
                .Set("role", roleName);
        }

        if (request.IsActive.HasValue)
        {
            updateDef = updateDef
                .Set("isActive", request.IsActive.Value)
                .Set("Status", request.IsActive.Value ? 1 : 0)
                .Set("status", request.IsActive.Value ? 1 : 0);
        }

        var result = await AccountsCollection.UpdateOneAsync(filter, updateDef, cancellationToken: ct);
        if (result.MatchedCount == 0)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        var updatedDoc = await AccountsCollection.Find(filter).FirstOrDefaultAsync(ct);
        if (updatedDoc != null)
        {
            int effectiveRoleId = GetIntSafe(updatedDoc, 0, "roleId", "RoleId");
            if (effectiveRoleId == (int)BMS.Core.Entities.UserRole.Lab && updatedDoc.TryGetValue("_id", out var idVal))
            {
                await SyncLabUserProfileAsync(
                    idVal,
                    GetStringSafe(updatedDoc, "fullName", "FullName"),
                    GetStringSafe(updatedDoc, "qualification"),
                    GetStringSafe(updatedDoc, "assignedRoom"),
                    ct);
            }
        }

        return Ok(new
        {
            success = true,
            message = "Account updated successfully.",
            data = updatedDoc != null ? MapBsonToUserDto(updatedDoc) : null
        });
    }

    private async Task SyncLabUserProfileAsync(BsonValue accountId, string fullName, string? qualification, string? assignedRoom, CancellationToken ct)
    {
        try
        {
            var labProfiles = _database.GetCollection<BsonDocument>("lab_user_profiles");
            var filter = Builders<BsonDocument>.Filter.Eq("_id", accountId);
            var update = Builders<BsonDocument>.Update
                .Set("full_name", fullName)
                .Set("qualification", string.IsNullOrWhiteSpace(qualification) ? "Cử nhân Kỹ thuật Xét nghiệm Y học" : qualification.Trim())
                .Set("assigned_room", string.IsNullOrWhiteSpace(assignedRoom) ? "LAB-ROOM-201" : assignedRoom.Trim())
                .Set("updated_at", DateTime.UtcNow)
                .Set("is_deleted", false)
                .SetOnInsert("created_at", DateTime.UtcNow)
                .SetOnInsert("revision", 1L);
            await labProfiles.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, ct);
        }
        catch
        {
        }
    }

    /// <summary>
    /// UC14 - Deactivates or removes a user account in MongoDB.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteUser(string id, CancellationToken ct = default)
    {
        if (this.IsSelf(id))
        {
            return BadRequest(new { success = false, message = "Không thể tự xóa tài khoản Quản trị viên đang đăng nhập." });
        }

        FilterDefinition<BsonDocument> filter = ObjectId.TryParse(id, out var objId)
            ? Builders<BsonDocument>.Filter.Eq("_id", objId)
            : Builders<BsonDocument>.Filter.Eq("_id", id);

        var existingDoc = await AccountsCollection.Find(filter).FirstOrDefaultAsync(ct);
        if (existingDoc == null)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        if (GetIntSafe(existingDoc, 0, "roleId", "RoleId") == (int)BMS.Core.Entities.UserRole.Admin
            && await CountOtherActiveAdminsAsync(id, ct) == 0)
        {
            return BadRequest(new { success = false, message = "Không thể xóa tài khoản Quản trị viên hoạt động duy nhất của hệ thống." });
        }

        var oldEmail = GetStringSafe(existingDoc, "email", "Email");
        var oldUsername = GetStringSafe(existingDoc, "username", "Username");
        var archivedUsername = string.IsNullOrWhiteSpace(oldUsername)
            ? $"deleted_{id}"
            : $"{oldUsername}.deleted.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var update = Builders<BsonDocument>.Update
            .Set("isDeleted", true)
            .Set("isActive", false)
            .Set("Status", 0)
            .Set("status", 0)
            .Set("Username", archivedUsername)
            .Set("username", archivedUsername)
            .Set("Email", "")
            .Set("email", "")
            .Set("PhoneNumber", "")
            .Set("phoneNumber", "")
            .Set("identityCardNumber", "")
            .Set("IdentityCardNumber", "");

        var result = await AccountsCollection.UpdateOneAsync(filter, update, cancellationToken: ct);
        if (result.MatchedCount == 0)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        try
        {
            var patientsCol = _database.GetCollection<BsonDocument>("patients");
            var patFilters = new List<FilterDefinition<BsonDocument>>
            {
                Builders<BsonDocument>.Filter.Eq("AccountId", id),
                Builders<BsonDocument>.Filter.Eq("userId", id)
            };
            if (ObjectId.TryParse(id, out var patOid))
            {
                patFilters.Add(Builders<BsonDocument>.Filter.Eq("AccountId", patOid));
            }
            await patientsCol.UpdateManyAsync(
                Builders<BsonDocument>.Filter.Or(patFilters),
                Builders<BsonDocument>.Update
                    .Set("AccountId", BsonNull.Value)
                    .Set("isGuest", true),
                cancellationToken: ct);
        }
        catch
        {
        }

        BMS.Infrastructure.Repositories.UserRepository.PurgeFromMemory(id, oldEmail, oldUsername);
        if (_bmsDbContext != null)
        {
            _bmsDbContext.Users.RemoveAll(u =>
                string.Equals(u.Id, id, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(oldEmail) && string.Equals(u.Email, oldEmail, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(oldUsername) && string.Equals(u.Username, oldUsername, StringComparison.OrdinalIgnoreCase)));
        }

        return Ok(new { success = true, message = "Account deleted successfully." });
    }

    /// <summary>
    /// UC14 - Toggles active status of an account.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpPatch("{id}/status")]
    public async Task<IActionResult> ToggleStatus(string id, [FromBody] ToggleStatusDto request, CancellationToken ct = default)
    {
        if (!request.IsActive && this.IsSelf(id))
        {
            return BadRequest(new { success = false, message = "Không thể tự khóa tài khoản Quản trị viên đang đăng nhập." });
        }

        FilterDefinition<BsonDocument> filter = ObjectId.TryParse(id, out var objId)
            ? Builders<BsonDocument>.Filter.Eq("_id", objId)
            : Builders<BsonDocument>.Filter.Eq("_id", id);

        var existingDoc = await AccountsCollection.Find(filter).FirstOrDefaultAsync(ct);
        if (existingDoc == null)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        if (!request.IsActive
            && GetIntSafe(existingDoc, 0, "roleId", "RoleId") == (int)BMS.Core.Entities.UserRole.Admin
            && await CountOtherActiveAdminsAsync(id, ct) == 0)
        {
            return BadRequest(new { success = false, message = "Không thể khóa tài khoản Quản trị viên hoạt động duy nhất của hệ thống." });
        }

        var update = Builders<BsonDocument>.Update
            .Set("isActive", request.IsActive)
            .Set("Status", request.IsActive ? 1 : 0)
            .Set("status", request.IsActive ? 1 : 0);

        var result = await AccountsCollection.UpdateOneAsync(filter, update, cancellationToken: ct);
        if (result.MatchedCount == 0)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        return Ok(new { success = true, message = $"Account has been {(request.IsActive ? "activated" : "deactivated")}." });
    }

    private async Task<long> CountOtherActiveAdminsAsync(string excludeId, CancellationToken ct)
    {
        var fb = Builders<BsonDocument>.Filter;
        var adminRole = fb.Or(
            fb.Eq("roleId", (int)BMS.Core.Entities.UserRole.Admin),
            fb.Eq("RoleId", (int)BMS.Core.Entities.UserRole.Admin));
        var active = fb.Ne("isDeleted", true) & fb.Ne("isActive", false) & fb.Ne("Status", 0) & fb.Ne("status", 0);
        var notExcluded = ObjectId.TryParse(excludeId, out var oid)
            ? fb.Ne("_id", oid) & fb.Ne("_id", excludeId)
            : fb.Ne("_id", excludeId);
        return await AccountsCollection.CountDocumentsAsync(adminRole & active & notExcluded, cancellationToken: ct);
    }

    /// <summary>
    /// UC14 - Administrative password reset for any system account.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpPost("{id}/reset-password")]
    public async Task<IActionResult> ResetPassword(string id, [FromBody] AdminResetPasswordDto request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.NewPassword))
        {
            return BadRequest(new { success = false, message = "New password is required." });
        }

        FilterDefinition<BsonDocument> filter = ObjectId.TryParse(id, out var objId)
            ? Builders<BsonDocument>.Filter.Eq("_id", objId)
            : Builders<BsonDocument>.Filter.Eq("_id", id);

        var salt = BCrypt.Net.BCrypt.GenerateSalt();
        var hash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword, salt);

        var update = Builders<BsonDocument>.Update
            .Set("passwordHash", hash)
            .Set("Password", hash);

        var result = await AccountsCollection.UpdateOneAsync(filter, update, cancellationToken: ct);
        if (result.MatchedCount == 0)
        {
            return NotFound(new { success = false, message = "Account not found." });
        }

        return Ok(new { success = true, message = "Password updated successfully." });
    }

    private static string GetStringSafe(BsonDocument doc, params string[] fieldNames)
    {
        foreach (var field in fieldNames)
        {
            if (doc.TryGetValue(field, out var val) && !val.IsBsonNull)
            {
                if (val.IsString) return val.AsString;
                return val.ToString() ?? "";
            }
        }
        return "";
    }

    private static int GetIntSafe(BsonDocument doc, int defaultVal, params string[] fieldNames)
    {
        foreach (var field in fieldNames)
        {
            if (doc.TryGetValue(field, out var val) && !val.IsBsonNull)
            {
                if (val.IsInt32) return val.AsInt32;
                if (val.IsInt64) return (int)val.AsInt64;
                if (int.TryParse(val.ToString(), out var parsed)) return parsed;
            }
        }
        return defaultVal;
    }

    private static bool GetBoolSafe(BsonDocument doc, bool defaultVal, params string[] fieldNames)
    {
        foreach (var field in fieldNames)
        {
            if (doc.TryGetValue(field, out var val) && !val.IsBsonNull)
            {
                if (val.IsBoolean) return val.AsBoolean;
                if (val.IsInt32) return val.AsInt32 == 1;
                if (bool.TryParse(val.ToString(), out var parsed)) return parsed;
            }
        }
        return defaultVal;
    }

    private static string GetDateSafe(BsonDocument doc, params string[] fieldNames)
    {
        foreach (var field in fieldNames)
        {
            if (doc.TryGetValue(field, out var val) && !val.IsBsonNull)
            {
                if (val.IsValidDateTime) return val.ToUniversalTime().ToString("o");
                if (DateTime.TryParse(val.ToString(), out var dt)) return dt.ToUniversalTime().ToString("o");
            }
        }
        return DateTime.UtcNow.ToString("o");
    }

    private static object MapBsonToUserDto(BsonDocument doc)
    {
        var id = doc.Contains("_id") ? doc["_id"].ToString() ?? "" : "";
        var username = GetStringSafe(doc, "username", "Username");
        var email = GetStringSafe(doc, "email", "Email");
        var fullName = GetStringSafe(doc, "fullName", "FullName");
        var phone = GetStringSafe(doc, "phoneNumber", "PhoneNumber", "phone", "Phone");

        int roleId = GetIntSafe(doc, 1, "roleId", "RoleId");
        bool isActive = GetBoolSafe(doc, true, "isActive", "IsActive", "status", "Status");

        string role = (RoleNames.FromRoleId(roleId == BMS.Core.Entities.User.LegacyPatientRoleId ? (int)BMS.Core.Entities.UserRole.Patient : roleId) ?? "unknown").ToLowerInvariant();

        var created = GetDateSafe(doc, "CreatedAt", "createdAt");

        return new
        {
            id,
            username,
            email,
            fullName,
            phone,
            roleId,
            role,
            isActive,
            status = isActive ? "active" : "inactive",
            employeeCode = GetStringSafe(doc, "employeeCode", "EmployeeCode"),
            identityCardNumber = GetStringSafe(doc, "identityCardNumber", "IdentityCardNumber"),
            gender = GetStringSafe(doc, "gender", "Gender"),
            dateOfBirth = GetStringSafe(doc, "dateOfBirth", "DateOfBirth"),
            licenseNumber = GetStringSafe(doc, "licenseNumber", "LicenseNumber"),
            licenseIssuedBy = GetStringSafe(doc, "licenseIssuedBy", "LicenseIssuedBy"),
            licenseExpiryDate = GetStringSafe(doc, "licenseExpiryDate", "LicenseExpiryDate"),
            qualification = GetStringSafe(doc, "qualification", "Qualification"),
            specialty = GetStringSafe(doc, "specialty", "Specialty"),
            department = GetStringSafe(doc, "department", "Department"),
            assignedRoom = GetStringSafe(doc, "assignedRoom", "AssignedRoom"),
            biosafetyLevel = GetStringSafe(doc, "biosafetyLevel", "BiosafetyLevel"),
            digitalSignatureCode = GetStringSafe(doc, "digitalSignatureCode", "DigitalSignatureCode"),
            createdAt = created
        };
    }
}

public class CreateUserAccountDto
{
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? PhoneNumber { get; set; }
    /// <summary>Required: 1 Admin, 2 Doctor, 3 Lab, 4 Receptionist, 5 Patient, 6 Manager (0 = not supplied => 400).</summary>
    public int RoleId { get; set; }
    public bool? IsActive { get; set; }
    public string? Password { get; set; }
    public string? EmployeeCode { get; set; }
    public string? IdentityCardNumber { get; set; }
    public string? Gender { get; set; }
    public string? DateOfBirth { get; set; }
    public string? LicenseNumber { get; set; }
    public string? LicenseIssuedBy { get; set; }
    public string? LicenseExpiryDate { get; set; }
    public string? Qualification { get; set; }
    public string? Specialty { get; set; }
    public string? Department { get; set; }
    public string? AssignedRoom { get; set; }
    public string? BiosafetyLevel { get; set; }
    public string? DigitalSignatureCode { get; set; }
}

public class UpdateUserAccountDto
{
    public string? FullName { get; set; }
    public string? Email { get; set; }
    public string? PhoneNumber { get; set; }
    public int RoleId { get; set; }
    public bool? IsActive { get; set; }
    public string? EmployeeCode { get; set; }
    public string? IdentityCardNumber { get; set; }
    public string? Gender { get; set; }
    public string? DateOfBirth { get; set; }
    public string? LicenseNumber { get; set; }
    public string? LicenseIssuedBy { get; set; }
    public string? LicenseExpiryDate { get; set; }
    public string? Qualification { get; set; }
    public string? Specialty { get; set; }
    public string? Department { get; set; }
    public string? AssignedRoom { get; set; }
    public string? BiosafetyLevel { get; set; }
    public string? DigitalSignatureCode { get; set; }
}

public class ToggleStatusDto
{
    public bool IsActive { get; set; }
}

public class AdminResetPasswordDto
{
    public string NewPassword { get; set; } = string.Empty;
}
