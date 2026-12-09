using BMS.Application.DTOs;
using BMS.Application.DTOs.Common;

namespace BMS.Application.Interfaces;

/// <summary>
/// Service contract for public and staff laboratory service catalog browsing and package search (UC01, UC21–UC25).
/// </summary>
/// <remarks>
/// Public callers (Guest, Patient) only receive active packages with published reference metadata.
/// Authorized staff callers may pass <c>includeInactive = true</c> to inspect archived or draft packages
/// for catalog maintenance without exposing them to patient booking flows.
/// </remarks>
public interface ITestPackageService
{
    /// <summary>
    /// Retrieves all active laboratory test packages grouped for catalog display,
    /// with optional category and keyword filtering.
    /// </summary>
    /// <param name="category">Optional clinical category name (e.g., Hematology, Biochemistry) to narrow results.</param>
    /// <param name="search">Optional case-insensitive keyword matched against package name, code, or description.</param>
    /// <param name="cancellationToken">Token used to cancel the asynchronous database query.</param>
    /// <returns>
    /// A <see cref="ServiceCatalogResponseDto"/> containing matching active packages,
    /// distinct category metadata, and total active package count.
    /// </returns>
    Task<ServiceCatalogResponseDto> GetServiceCatalogAsync(
        string? category = null,
        string? search = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes paginated, multi-criteria search across laboratory test packages
    /// supporting keyword matching, price range bounds, category, sample tube type, and sorting.
    /// </summary>
    /// <param name="request">Structured filter, sort, and pagination parameters from the client query.</param>
    /// <param name="includeInactive">
    /// When <c>true</c>, includes inactive/archived packages for administrative review;
    /// defaults to <c>false</c> to protect patient booking integrity.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the asynchronous database query.</param>
    /// <returns>A <see cref="PagedResult{T}"/> of <see cref="TestPackageDto"/> records matching the criteria.</returns>
    Task<PagedResult<TestPackageDto>> SearchTestPackagesAsync(
        TestPackageSearchRequest request,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a single active test package by its internal document identifier or business package code.
    /// </summary>
    /// <param name="id">MongoDB document ID or business <c>PackageCode</c> (e.g., <c>PKG-CBC</c>).</param>
    /// <param name="cancellationToken">Token used to cancel the asynchronous lookup.</param>
    /// <returns>The matching <see cref="TestPackageDto"/> if active and found; otherwise <c>null</c>.</returns>
    Task<TestPackageDto?> GetByIdAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a single test package by its internal document identifier or business package code
    /// with explicit control over inactive-package visibility.
    /// </summary>
    /// <param name="id">MongoDB document ID or business <c>PackageCode</c>.</param>
    /// <param name="includeInactive">When <c>true</c>, allows resolving inactive packages for historical orders or staff review.</param>
    /// <param name="cancellationToken">Token used to cancel the asynchronous lookup.</param>
    /// <returns>The matching <see cref="TestPackageDto"/> if found under the visibility rule; otherwise <c>null</c>.</returns>
    Task<TestPackageDto?> GetByIdAsync(
        string id,
        bool includeInactive,
        CancellationToken cancellationToken = default);
}