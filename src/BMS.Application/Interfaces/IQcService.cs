using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BMS.Application.DTOs.QualityControl;

namespace BMS.Application.Interfaces;

/// <summary>
/// Service contract for Internal Quality Control (IQC) lot management, Levey-Jennings trending,
/// Westgard multi-rule evaluation (<c>1_2s</c>, <c>1_3s</c>, <c>2_2s</c>, <c>R_4s</c>, <c>4_1s</c>),
/// and CAPA sign-off workflows (UC111–UC118).
/// </summary>
/// <remarks>
/// Rejection-level Westgard violations place an operational lock on starting new analytical runs
/// for the affected analyzer until a Manager records and signs off on corrective/preventive action.
/// </remarks>
public interface IQcService
{
    /// <summary>
    /// Retrieves configured IQC control lots with optional active-status and analyte filtering.
    /// </summary>
    /// <param name="activeOnly">When <c>true</c>, returns only active non-expired lots; <c>null</c> returns all lots.</param>
    /// <param name="analyte">Optional analyte name/code filter (e.g., <c>Glucose</c>, <c>HGB</c>).</param>
    /// <param name="ct">Token used to cancel the asynchronous query.</param>
    /// <returns>List of <see cref="QcLotDto"/> entries.</returns>
    Task<List<QcLotDto>> GetLotsAsync(bool? activeOnly = null, string? analyte = null, CancellationToken ct = default);

    /// <summary>
    /// Retrieves a single IQC control lot by its identifier.
    /// </summary>
    /// <param name="lotId">Control lot document identifier.</param>
    /// <param name="ct">Token used to cancel the asynchronous lookup.</param>
    /// <returns>The matching <see cref="QcLotDto"/> if found; otherwise <c>null</c>.</returns>
    Task<QcLotDto?> GetLotByIdAsync(string lotId, CancellationToken ct = default);

    /// <summary>
    /// Creates a new IQC control lot with validated target mean, positive standard deviation, and expiry metadata.
    /// </summary>
    /// <param name="dto">Validated control lot parameters.</param>
    /// <param name="ct">Token used to cancel the asynchronous creation.</param>
    /// <returns>The persisted <see cref="QcLotDto"/>.</returns>
    Task<QcLotDto> CreateLotAsync(CreateQcLotDto dto, CancellationToken ct = default);

    /// <summary>
    /// Updates target parameters or metadata on an existing IQC control lot.
    /// </summary>
    /// <param name="lotId">Target control lot identifier.</param>
    /// <param name="dto">Updated lot configuration values.</param>
    /// <param name="ct">Token used to cancel the asynchronous update.</param>
    /// <returns>The updated <see cref="QcLotDto"/>.</returns>
    Task<QcLotDto> UpdateLotAsync(string lotId, UpdateQcLotDto dto, CancellationToken ct = default);

    /// <summary>
    /// Toggles the active/inactive operational state of an IQC control lot.
    /// </summary>
    /// <param name="lotId">Target control lot identifier.</param>
    /// <param name="ct">Token used to cancel the asynchronous update.</param>
    /// <returns><c>true</c> if the lot status was toggled; otherwise <c>false</c>.</returns>
    Task<bool> ToggleLotStatusAsync(string lotId, CancellationToken ct = default);

    /// <summary>
    /// Records a new IQC measurement run, computes its standardized Z-score <c>(x - mean) / SD</c>,
    /// evaluates Westgard multi-rules against recent lot history, and flags warnings or rejection locks.
    /// </summary>
    /// <param name="dto">Observed control measurement, lot reference, and operator metadata.</param>
    /// <param name="ct">Token used to cancel the asynchronous evaluation.</param>
    /// <returns>A <see cref="QcEvaluationResultDto"/> containing Z-score, triggered rules, and lock status.</returns>
    Task<QcEvaluationResultDto> RecordRunAsync(RecordQcRunDto dto, CancellationToken ct = default);

    /// <summary>
    /// Retrieves sequential IQC measurements and statistical control boundaries (<c>±1SD</c>, <c>±2SD</c>, <c>±3SD</c>)
    /// for rendering the Levey-Jennings quality chart.
    /// </summary>
    /// <param name="lotId">Target control lot identifier.</param>
    /// <param name="ct">Token used to cancel the asynchronous query.</param>
    /// <returns>A <see cref="LeveyJenningsChartDto"/> containing target mean, SD lines, and plotted run points.</returns>
    Task<LeveyJenningsChartDto> GetLeveyJenningsDataAsync(string lotId, CancellationToken ct = default);

    /// <summary>
    /// Records Manager CAPA sign-off for an out-of-control QC violation run, releasing the analyzer QC lock
    /// so new analytical runs may resume.
    /// </summary>
    /// <param name="runId">Identifier of the flagged QC run requiring corrective action.</param>
    /// <param name="dto">Documented root-cause analysis, corrective action, and approver metadata.</param>
    /// <param name="ct">Token used to cancel the asynchronous sign-off.</param>
    /// <returns>The updated <see cref="QcEvaluationResultDto"/> reflecting resolved CAPA state.</returns>
    Task<QcEvaluationResultDto> SignoffCorrectiveActionAsync(string runId, QcSignoffRequestDto dto, CancellationToken ct = default);

    /// <summary>
    /// Aggregates laboratory-wide IQC surveillance KPIs (active lots, pass/warning/reject counts, open locks).
    /// </summary>
    /// <param name="ct">Token used to cancel the asynchronous aggregation.</param>
    /// <returns>A <see cref="QcDashboardSummaryDto"/> snapshot for the Manager QC dashboard.</returns>
    Task<QcDashboardSummaryDto> GetDashboardSummaryAsync(CancellationToken ct = default);

    /// <summary>
    /// Retrieves all unresolved out-of-control QC rejection locks and active Westgard warning flags.
    /// </summary>
    /// <param name="ct">Token used to cancel the asynchronous query.</param>
    /// <returns>List of active <see cref="QcEvaluationResultDto"/> alerts requiring review or CAPA sign-off.</returns>
    Task<List<QcEvaluationResultDto>> GetActiveQcFlagsAsync(CancellationToken ct = default);
}
