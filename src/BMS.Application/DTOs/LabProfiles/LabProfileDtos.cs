using System.ComponentModel.DataAnnotations;

namespace BMS.Application.DTOs.LabProfiles;

/// <summary>
/// Query parameters for filtering and paginating laboratory staff professional profiles (UC96).
/// </summary>
/// <remarks>
/// Applying <see cref="CreatedFrom"/> or <see cref="CreatedTo"/> excludes legacy profiles that have no creation timestamp.
/// </remarks>
public sealed class LabProfileFilterDto
{
    /// <summary>Optional free-text search matching staff full name or qualification.</summary>
    [StringLength(100)] public string? Search { get; set; }
    /// <summary>Optional laboratory room identifier filter.</summary>
    [StringLength(100)] public string? RoomId { get; set; }
    /// <summary>Inclusive lower bound (UTC/clinic date) on profile creation date.</summary>
    public DateTime? CreatedFrom { get; set; }
    /// <summary>Inclusive upper bound (UTC/clinic date) on profile creation date.</summary>
    public DateTime? CreatedTo { get; set; }
    /// <summary>1-based page index (1–10,000).</summary>
    [Range(1, 10000)] public int Page { get; set; } = 1;
    /// <summary>Number of profiles per page (1–100).</summary>
    [Range(1, 100)] public int PageSize { get; set; } = 20;
}

/// <summary>
/// Read projection of a laboratory staff member's professional profile.
/// </summary>
/// <param name="Id">Linked staff account identifier (primary key of the profile).</param>
/// <param name="FullName">Full professional display name.</param>
/// <param name="Qualification">Academic degrees, certifications, or specialization details.</param>
/// <param name="AssignedRoom">Identifier of the assigned laboratory room.</param>
/// <param name="RoomName">Resolved display name of <paramref name="AssignedRoom"/>.</param>
/// <param name="Revision">Optimistic concurrency version incremented on every write.</param>
/// <param name="CreatedAt">UTC timestamp when the profile was created, if recorded.</param>
/// <param name="UpdatedAt">UTC timestamp of the most recent update, if recorded.</param>
public sealed record LabProfileDto(string Id, string FullName, string Qualification, string AssignedRoom,
    string RoomName, long Revision, DateTime? CreatedAt, DateTime? UpdatedAt);

/// <summary>
/// Paginated response envelope for laboratory staff professional profiles.
/// </summary>
/// <param name="Items">Profiles on the requested page.</param>
/// <param name="Total">Total matching profiles across all pages.</param>
/// <param name="Page">Current 1-based page number.</param>
/// <param name="PageSize">Maximum page size applied.</param>
/// <param name="TotalPages">Total number of pages computed from <paramref name="Total"/> and <paramref name="PageSize"/>.</param>
public sealed record LabProfileListDto(List<LabProfileDto> Items, long Total, int Page, int PageSize, int TotalPages);

/// <summary>
/// Request payload for creating a laboratory staff professional profile (UC97).
/// </summary>
/// <remarks>
/// Captures professional details only; creating a profile never provisions a login account or modifies credentials.
/// </remarks>
public sealed class CreateLabProfileDto
{
    /// <summary>Identifier of an existing active Lab Technician or Head of Lab account without a profile.</summary>
    [Required, StringLength(100)] public string AccountId { get; set; } = "";
    /// <summary>Full professional name of the laboratory staff member.</summary>
    [Required, StringLength(200)] public string FullName { get; set; } = "";
    /// <summary>Professional qualification, license, or training credentials.</summary>
    [Required, StringLength(500)] public string Qualification { get; set; } = "";
    /// <summary>Identifier of an active laboratory room to assign the staff member to.</summary>
    [Required, StringLength(100)] public string AssignedRoom { get; set; } = "";
    /// <summary>Audit justification for creating the profile (5–500 characters).</summary>
    [Required, StringLength(500, MinimumLength = 5)] public string Reason { get; set; } = "";
}

/// <summary>
/// Paginated list of eligible laboratory staff accounts available for profile linking.
/// </summary>
/// <param name="Items">Eligible staff account summaries on the current page.</param>
/// <param name="Total">Total eligible accounts matching the search query.</param>
/// <param name="Page">Current 1-based page index.</param>
/// <param name="PageSize">Page size applied.</param>
/// <param name="TotalPages">Total number of available pages.</param>
public sealed record LabProfileAccountsDto(List<BMS.Core.Entities.LabProfileAccount> Items, long Total, int Page, int PageSize, int TotalPages);

/// <summary>
/// Request payload for updating an existing laboratory staff professional profile (UC98).
/// </summary>
/// <remarks>
/// The linked account identity is immutable. Callers must provide <see cref="ExpectedRevision"/>
/// matching the version they loaded to enforce optimistic concurrency control.
/// </remarks>
public sealed class UpdateLabProfileDto
{
    /// <summary>Updated full professional name.</summary>
    [Required, StringLength(200)] public string FullName { get; set; } = "";
    /// <summary>Updated qualification and certification details.</summary>
    [Required, StringLength(500)] public string Qualification { get; set; } = "";
    /// <summary>Updated active laboratory room identifier.</summary>
    [Required, StringLength(100)] public string AssignedRoom { get; set; } = "";
    /// <summary>Audit justification for the modification (5–500 characters).</summary>
    [Required, StringLength(500, MinimumLength = 5)] public string Reason { get; set; } = "";
    /// <summary>Optimistic concurrency revision token previously read by the client.</summary>
    [Required, Range(typeof(long), "0", "9223372036854775806")] public long? ExpectedRevision { get; set; }
}

/// <summary>
/// Request payload for logically archiving/deleting a laboratory staff professional profile (UC99).
/// </summary>
/// <remarks>
/// Requires both the last-read revision token and a traceable audit reason.
/// </remarks>
public sealed class DeleteLabProfileDto
{
    /// <summary>Optimistic concurrency revision token previously read by the client.</summary>
    [Required, Range(typeof(long), "0", "9223372036854775806")] public long? ExpectedRevision { get; set; }
    /// <summary>Audit justification for archiving the profile (5–500 characters).</summary>
    [Required, StringLength(500, MinimumLength = 5)] public string Reason { get; set; } = "";
}
