using BMS.Application.DTOs.LabProfiles;
using BMS.Core.Entities;

namespace BMS.Application.Interfaces;

/// <summary>
/// Service contract for Laboratory staff professional profile management (UC96–UC99).
/// </summary>
/// <remarks>
/// Manages professional credentials (<c>FullName</c>, <c>Qualification</c>, <c>AssignedRoom</c>)
/// stored in <c>lab_user_profiles</c> independently of login credentials in <c>accounts</c>.
/// All mutations enforce optimistic concurrency (<c>ExpectedRevision</c>), mandatory audit reasons (5–500 chars),
/// and shift-assignment protection on archival.
/// </remarks>
public interface ILabProfileService
{
    /// <summary>
    /// Returns a bounded, paginated directory of active Lab professional profiles matching the supplied filters.
    /// </summary>
    /// <param name="filter">Search keyword, room filter, creation-date bounds, and pagination settings.</param>
    /// <param name="ct">Token used to cancel the asynchronous query.</param>
    /// <returns>A <see cref="LabProfileListDto"/> containing matching profiles and total counts.</returns>
    Task<LabProfileListDto> ListAsync(LabProfileFilterDto filter, CancellationToken ct = default);

    /// <summary>
    /// Loads a single Lab professional profile by its linked staff account identifier.
    /// </summary>
    /// <param name="id">Linked Lab staff account ID.</param>
    /// <param name="ct">Token used to cancel the asynchronous lookup.</param>
    /// <returns>The <see cref="LabProfileDto"/> if found; otherwise <c>null</c>.</returns>
    Task<LabProfileDto?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Retrieves active laboratory room references eligible for staff profile assignment.
    /// </summary>
    /// <param name="ct">Token used to cancel the asynchronous query.</param>
    /// <returns>List of active <see cref="LabProfileRoom"/> projections.</returns>
    Task<List<LabProfileRoom>> RoomsAsync(CancellationToken ct = default);

    /// <summary>
    /// Searches active Lab staff accounts (safe projection without password or PII) indicating whether
    /// each account already owns a professional profile.
    /// </summary>
    /// <param name="search">Optional keyword matched against full name or username.</param>
    /// <param name="page">1-based page index.</param>
    /// <param name="pageSize">Maximum items per page (1–100).</param>
    /// <param name="ct">Token used to cancel the asynchronous query.</param>
    /// <returns>A <see cref="LabProfileAccountsDto"/> paginated account list.</returns>
    Task<LabProfileAccountsDto> AccountsAsync(string? search, int page, int pageSize, CancellationToken ct = default);

    /// <summary>
    /// Creates a new professional profile linked 1-1 to an eligible active Lab staff account (Admin only).
    /// </summary>
    /// <param name="input">Validated profile attributes and mandatory audit reason.</param>
    /// <param name="actor">Authenticated administrator performing the creation.</param>
    /// <param name="ct">Token used to cancel the asynchronous creation.</param>
    /// <returns>The newly created <see cref="LabProfileDto"/>.</returns>
    Task<LabProfileDto> CreateAsync(CreateLabProfileDto input, LabProfileActor actor, CancellationToken ct = default);

    /// <summary>
    /// Updates professional attributes of an existing Lab profile with optimistic concurrency verification (Admin only).
    /// </summary>
    /// <param name="id">Linked staff account ID (immutable).</param>
    /// <param name="input">Updated details, expected revision number, and mandatory audit reason.</param>
    /// <param name="actor">Authenticated administrator performing the update.</param>
    /// <param name="ct">Token used to cancel the asynchronous update.</param>
    /// <returns>The updated <see cref="LabProfileDto"/> with incremented revision.</returns>
    Task<LabProfileDto> UpdateAsync(string id, UpdateLabProfileDto input, LabProfileActor actor, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes (archives) a Lab professional profile while preserving login credentials and historical audit logs (Admin only).
    /// Rejected with a conflict error if the staff member has active or upcoming shift assignments.
    /// </summary>
    /// <param name="id">Linked staff account ID.</param>
    /// <param name="input">Expected revision number and mandatory archival reason (5–500 chars).</param>
    /// <param name="actor">Authenticated administrator performing the archival.</param>
    /// <param name="ct">Token used to cancel the asynchronous operation.</param>
    Task DeleteAsync(string id, DeleteLabProfileDto input, LabProfileActor actor, CancellationToken ct = default);
}
