using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Threading;
using BMS.Application.DTOs.QC;
using BMS.Application.Interfaces;
using BMS.Core.Entities;
using BMS.Core.Interfaces;

namespace BMS.Application.Services
{
    /// <summary>
    /// Service managing Quality Control (QC) flags, analyzer rules, and resolution states.
    /// Operates directly on live MongoDB records without hardcoded seed data.
    /// </summary>
    public class QcFlagService : IQcFlagService
    {
        private readonly IQcFlagRepository _repository;

        /// <summary>Creates the service over the QC flag repository.</summary>
        public QcFlagService(IQcFlagRepository repository)
        {
            _repository = repository;
        }

        /// <summary>
        /// Retrieves filtered QC flags from MongoDB based on status, severity, analyzer, or parameter.
        /// </summary>
        public Task<IReadOnlyList<QcFlag>> GetAllAsync(string? status, string? severity, string? analyzerId, string? parameter, CancellationToken ct = default)
            => _repository.GetAllAsync(status, severity, analyzerId, parameter, ct);

        /// <summary>
        /// Retrieves a single QC flag record by identifier.
        /// </summary>
        public Task<QcFlag?> GetByIdAsync(string id, CancellationToken ct = default) => _repository.GetByIdAsync(id, ct);

        private const decimal MinFlagValue = 0m;
        private const decimal MinPositiveTarget = 0.001m;
        private const decimal MaxFlagValue = 100_000m;
        private const int MinResolutionNotesLength = 10;

        private static readonly HashSet<string> AllowedSeverities = new(StringComparer.OrdinalIgnoreCase)
        {
            "LOW", "MEDIUM", "HIGH", "CRITICAL"
        };

        private static readonly HashSet<string> AllowedStatuses = new(StringComparer.OrdinalIgnoreCase)
        {
            "ACTIVE", "INVESTIGATING", "RESOLVED", "DISMISSED"
        };

        /// <summary>
        /// Creates a new QC flag triggered by an analyzer threshold rule or manual inspection
        /// after validating clinical numeric bounds (Observed/Target in [0..100000], LowerLimit &lt; UpperLimit, valid severity/status).
        /// </summary>
        /// <param name="dto">QC flag creation payload.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The created <see cref="QcFlag"/>.</returns>
        public async Task<QcFlag> CreateAsync(CreateQcFlagDto dto, CancellationToken ct = default)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));
            if (string.IsNullOrWhiteSpace(dto.Parameter)) throw new ArgumentException("Chỉ số xét nghiệm (Parameter) không được để trống.", nameof(dto));
            if (string.IsNullOrWhiteSpace(dto.AnalyzerId)) throw new ArgumentException("Mã máy phân tích (AnalyzerId) không được để trống.", nameof(dto));
            if (string.IsNullOrWhiteSpace(dto.Unit)) throw new ArgumentException("Đơn vị đo (Unit) không được để trống.", nameof(dto));

            if (dto.ObservedValue < MinFlagValue || dto.ObservedValue > MaxFlagValue)
            {
                throw new ArgumentException($"Giá trị đo thực tế (ObservedValue) phải nằm trong khoảng {MinFlagValue} đến {MaxFlagValue:N0}.", nameof(dto));
            }
            if (dto.TargetValue < MinPositiveTarget || dto.TargetValue > MaxFlagValue)
            {
                throw new ArgumentException($"Giá trị đích (TargetValue) phải nằm trong khoảng {MinPositiveTarget} đến {MaxFlagValue:N0}.", nameof(dto));
            }
            if (dto.LowerLimit < MinFlagValue || dto.UpperLimit > MaxFlagValue)
            {
                throw new ArgumentException($"Giới hạn dưới/trên phải nằm trong khoảng {MinFlagValue} đến {MaxFlagValue:N0}.", nameof(dto));
            }
            if (dto.UpperLimit > 0 && dto.LowerLimit >= dto.UpperLimit)
            {
                throw new ArgumentException("Giới hạn dưới (LowerLimit) phải nhỏ hơn giới hạn trên (UpperLimit).", nameof(dto));
            }

            string normalizedSeverity = string.IsNullOrWhiteSpace(dto.Severity) ? "HIGH" : dto.Severity.Trim().ToUpperInvariant();
            if (!AllowedSeverities.Contains(normalizedSeverity))
            {
                throw new ArgumentException("Mức độ nghiêm trọng (Severity) không hợp lệ (chỉ nhận LOW, MEDIUM, HIGH, CRITICAL).", nameof(dto));
            }

            string normalizedStatus = string.IsNullOrWhiteSpace(dto.Status) ? "ACTIVE" : dto.Status.Trim().ToUpperInvariant();
            if (!AllowedStatuses.Contains(normalizedStatus))
            {
                throw new ArgumentException("Trạng thái cờ QC không hợp lệ (chỉ nhận ACTIVE, INVESTIGATING, RESOLVED, DISMISSED).", nameof(dto));
            }

            var flag = new QcFlag
            {
                FlagId = $"QC-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString()[..6].ToUpper()}",
                FlagCode = !string.IsNullOrWhiteSpace(dto.FlagCode) ? dto.FlagCode.Trim().ToUpperInvariant() : $"QC-ERR-{RandomNumberGenerator.GetInt32(100, 1000)}",
                AnalyzerId = dto.AnalyzerId.Trim(),
                AnalyzerName = (dto.AnalyzerName ?? string.Empty).Trim(),
                Parameter = dto.Parameter.Trim(),
                RuleType = (dto.RuleType ?? string.Empty).Trim(),
                Severity = normalizedSeverity,
                Status = normalizedStatus,
                ObservedValue = Math.Round(dto.ObservedValue, 3),
                TargetValue = Math.Round(dto.TargetValue, 3),
                LowerLimit = Math.Round(dto.LowerLimit, 3),
                UpperLimit = Math.Round(dto.UpperLimit, 3),
                Unit = dto.Unit.Trim(),
                SampleBarcode = dto.SampleBarcode?.Trim(),
                TriggeredAt = DateTime.UtcNow,
                TriggeredBy = dto.TriggeredBy ?? "Kỹ thuật viên phòng Lab",
                ResolutionNotes = dto.ResolutionNotes?.Trim(),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            await _repository.AddAsync(flag, ct);
            return flag;
        }

        /// <summary>
        /// Updates resolution details, severity, or status of an existing QC flag.
        /// Requires at least 10 characters of resolution notes when closing a flag as RESOLVED or DISMISSED.
        /// </summary>
        /// <param name="id">QC flag identifier.</param>
        /// <param name="dto">Update payload.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The updated <see cref="QcFlag"/>, or null if not found.</returns>
        public async Task<QcFlag?> UpdateAsync(string id, UpdateQcFlagDto dto, CancellationToken ct = default)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));
            var existing = await _repository.GetByIdAsync(id, ct);
            if (existing == null) return null;

            if (!string.IsNullOrWhiteSpace(dto.Status))
            {
                string normalizedStatus = dto.Status.Trim().ToUpperInvariant();
                if (!AllowedStatuses.Contains(normalizedStatus))
                {
                    throw new ArgumentException("Trạng thái cờ QC không hợp lệ.", nameof(dto));
                }

                if (normalizedStatus == "RESOLVED" || normalizedStatus == "DISMISSED")
                {
                    string effectiveNotes = !string.IsNullOrWhiteSpace(dto.ResolutionNotes)
                        ? dto.ResolutionNotes.Trim()
                        : (existing.ResolutionNotes ?? string.Empty).Trim();

                    if (effectiveNotes.Length < MinResolutionNotesLength)
                    {
                        throw new ArgumentException($"Vui lòng nhập ghi chú biện pháp khắc phục tối thiểu {MinResolutionNotesLength} ký tự trước khi đóng cảnh báo.", nameof(dto));
                    }

                    existing.ResolvedAt = DateTime.UtcNow;
                    existing.ResolvedBy = dto.ResolvedBy ?? "Kỹ thuật viên Lab";
                }

                existing.Status = normalizedStatus;
            }

            if (!string.IsNullOrWhiteSpace(dto.Severity))
            {
                string normalizedSeverity = dto.Severity.Trim().ToUpperInvariant();
                if (!AllowedSeverities.Contains(normalizedSeverity))
                {
                    throw new ArgumentException("Mức độ nghiêm trọng (Severity) không hợp lệ.", nameof(dto));
                }
                existing.Severity = normalizedSeverity;
            }

            if (!string.IsNullOrWhiteSpace(dto.ResolutionNotes)) existing.ResolutionNotes = dto.ResolutionNotes.Trim();
            if (dto.ObservedValue.HasValue)
            {
                if (dto.ObservedValue.Value < MinFlagValue || dto.ObservedValue.Value > MaxFlagValue)
                    throw new ArgumentException($"Giá trị đo phải nằm trong khoảng {MinFlagValue} đến {MaxFlagValue:N0}.", nameof(dto));
                existing.ObservedValue = Math.Round(dto.ObservedValue.Value, 3);
            }
            if (dto.TargetValue.HasValue)
            {
                if (dto.TargetValue.Value < MinPositiveTarget || dto.TargetValue.Value > MaxFlagValue)
                    throw new ArgumentException($"Giá trị đích phải nằm trong khoảng {MinPositiveTarget} đến {MaxFlagValue:N0}.", nameof(dto));
                existing.TargetValue = Math.Round(dto.TargetValue.Value, 3);
            }
            if (dto.LowerLimit.HasValue) existing.LowerLimit = Math.Round(dto.LowerLimit.Value, 3);
            if (dto.UpperLimit.HasValue) existing.UpperLimit = Math.Round(dto.UpperLimit.Value, 3);
            if (existing.UpperLimit > 0 && existing.LowerLimit >= existing.UpperLimit)
            {
                throw new ArgumentException("Giới hạn dưới (LowerLimit) phải nhỏ hơn giới hạn trên (UpperLimit).", nameof(dto));
            }

            existing.UpdatedAt = DateTime.UtcNow;

            return await _repository.UpdateAsync(existing, ct) ? existing : null;
        }

        /// <summary>
        /// Deletes a QC flag record from MongoDB.
        /// </summary>
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => _repository.DeleteAsync(id, ct);

        /// <summary>
        /// Computes real-time QC metrics based on actual records in MongoDB.
        /// </summary>
        public async Task<QcFlagStatisticsDto> GetStatisticsAsync(CancellationToken ct = default)
        {
            return new QcFlagStatisticsDto(
                await _repository.CountAsync(ct: ct),
                await _repository.CountAsync(status: "ACTIVE", ct: ct),
                await _repository.CountAsync(status: "INVESTIGATING", ct: ct),
                await _repository.CountAsync(status: "RESOLVED", ct: ct),
                await _repository.CountAsync(severity: "CRITICAL", ct: ct));
        }
    }
}
