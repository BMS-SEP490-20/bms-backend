using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BMS.Application.DTOs.QualityControl;
using BMS.Application.Interfaces;
using BMS.Core.Entities;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace BMS.Application.Services;

/// <summary>
/// Production implementation of <see cref="IQcService"/> providing Internal Quality Control (IQC)
/// lot management, Levey-Jennings chart series generation, and Westgard multi-rule evaluation (UC95, UC111–UC118).
/// </summary>
/// <remarks>
/// Adheres to ISO 15189 quality requirements and CLSI C24-A3 guidelines with write-through MongoDB persistence
/// backed by an in-memory cache for low-latency Westgard rule evaluation.
/// </remarks>
public class QcService : IQcService
{
    private readonly IMongoDatabase? _database;
    private readonly ILogger<QcService> _logger;

    private static readonly ConcurrentDictionary<string, QcLot> _lots = new(
        InitializeSeedLots().ToDictionary(l => l.Id, l => l)
    );

    private static readonly ConcurrentDictionary<string, List<QcRun>> _runsByLot = new(
        InitializeSeedRuns().GroupBy(r => r.LotId).ToDictionary(g => g.Key, g => g.ToList())
    );

    private static bool _dbInitialized;

    /// <summary>
    /// Initializes a new instance of <see cref="QcService"/>.
    /// </summary>
    /// <param name="logger">Structured logger for QC lot creation, violations, and CAPA sign-offs.</param>
    /// <param name="database">Optional MongoDB database instance; when omitted, runs purely in-memory for tests.</param>
    public QcService(ILogger<QcService> logger, IMongoDatabase? database = null)
    {
        _logger = logger;
        _database = database;
    }

    /// <summary>
    /// Lazily synchronizes the in-memory QC lot and run caches with MongoDB on first access,
    /// seeding default control lots and runs if the collections are empty.
    /// </summary>
    private async Task EnsureMongoLoadedAsync(CancellationToken ct)
    {
        if (_database == null || _dbInitialized) return;
        try
        {
            var lotsCol = _database.GetCollection<QcLot>("qc_lots");
            var runsCol = _database.GetCollection<QcRun>("qc_runs");
            var existingLots = await lotsCol.Find(Builders<QcLot>.Filter.Empty).ToListAsync(ct);
            if (existingLots.Count == 0)
            {
                foreach (var seedLot in _lots.Values)
                {
                    await lotsCol.ReplaceOneAsync(
                        Builders<QcLot>.Filter.Eq(l => l.Id, seedLot.Id),
                        seedLot,
                        new ReplaceOptions { IsUpsert = true },
                        ct);
                }
                foreach (var seedRun in _runsByLot.Values.SelectMany(r => r))
                {
                    await runsCol.ReplaceOneAsync(
                        Builders<QcRun>.Filter.Eq(r => r.Id, seedRun.Id),
                        seedRun,
                        new ReplaceOptions { IsUpsert = true },
                        ct);
                }
            }
            else
            {
                foreach (var dbLot in existingLots)
                {
                    _lots[dbLot.Id] = dbLot;
                }
                var existingRuns = await runsCol.Find(Builders<QcRun>.Filter.Empty).ToListAsync(ct);
                foreach (var g in existingRuns.GroupBy(r => r.LotId))
                {
                    _runsByLot[g.Key] = g.OrderBy(r => r.RunNumber).ToList();
                }
            }
            _dbInitialized = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể đồng bộ dữ liệu QC với MongoDB, tiếp tục sử dụng bộ nhớ.");
        }
    }

    private async Task PersistLotToMongoAsync(QcLot lot, CancellationToken ct)
    {
        if (_database == null) return;
        try
        {
            var lotsCol = _database.GetCollection<QcLot>("qc_lots");
            await lotsCol.ReplaceOneAsync(
                Builders<QcLot>.Filter.Eq(l => l.Id, lot.Id),
                lot,
                new ReplaceOptions { IsUpsert = true },
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể lưu lô QC {LotId} vào MongoDB.", lot.Id);
        }
    }

    private async Task PersistRunToMongoAsync(QcRun run, CancellationToken ct)
    {
        if (_database == null) return;
        try
        {
            var runsCol = _database.GetCollection<QcRun>("qc_runs");
            await runsCol.ReplaceOneAsync(
                Builders<QcRun>.Filter.Eq(r => r.Id, run.Id),
                run,
                new ReplaceOptions { IsUpsert = true },
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể lưu lượt chạy QC {RunId} vào MongoDB.", run.Id);
        }
    }

    /// <inheritdoc />
    public async Task<List<QcLotDto>> GetLotsAsync(bool? activeOnly = null, string? analyte = null, CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        var query = _lots.Values.AsEnumerable();

        if (activeOnly.HasValue)
        {
            query = query.Where(l => l.IsActive == activeOnly.Value);
        }

        if (!string.IsNullOrWhiteSpace(analyte))
        {
            query = query.Where(l => l.AnalyteName.Contains(analyte, StringComparison.OrdinalIgnoreCase));
        }

        var result = query
            .OrderBy(l => l.AnalyteName)
            .ThenBy(l => l.Level)
            .Select(MapLotToDto)
            .ToList();

        return await Task.FromResult(result);
    }

    /// <inheritdoc />
    public async Task<QcLotDto?> GetLotByIdAsync(string lotId, CancellationToken ct = default)
    {
        if (_lots.TryGetValue(lotId, out var lot))
        {
            return await Task.FromResult(MapLotToDto(lot));
        }
        return await Task.FromResult<QcLotDto?>(null);
    }

    private const double MinTargetMean = 0.001;
    private const double MaxTargetMean = 100_000.0;
    private const double MinTargetSd = 0.0001;
    private const double MaxCvRatio = 0.30;
    private const double MinMeasuredValue = 0.001;
    private const double MaxMeasuredValue = 100_000.0;
    private const double MaxPlausibleAbsZScore = 10.0;

    /// <summary>
    /// Creates a new internal quality control (IQC) lot after validating clinical statistical bounds
    /// (positive finite Mean/SD, CV &le; 30% so Mean - 3SD &gt; 0, valid level 1..3, future expiry, and unique lot number).
    /// </summary>
    /// <param name="dto">QC lot creation payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The created <see cref="QcLotDto"/>.</returns>
    public async Task<QcLotDto> CreateLotAsync(CreateQcLotDto dto, CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        if (dto == null) throw new ArgumentNullException(nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.LotNumber)) throw new ArgumentException("Mã số lô (Lot Number) không được để trống.", nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.AnalyteName)) throw new ArgumentException("Tên chỉ số xét nghiệm (Analyte) không được để trống.", nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.Unit)) throw new ArgumentException("Đơn vị đo (Unit) không được để trống.", nameof(dto));
        if (dto.Level < 1 || dto.Level > 3) throw new ArgumentException("Mức kiểm chuẩn (Level) phải nằm trong khoảng 1 đến 3.", nameof(dto));

        if (!double.IsFinite(dto.TargetMean) || dto.TargetMean < MinTargetMean || dto.TargetMean > MaxTargetMean)
        {
            throw new ArgumentException($"Giá trị trung bình đích (Target Mean) phải nằm trong khoảng {MinTargetMean} đến {MaxTargetMean:N0}.", nameof(dto));
        }

        if (!double.IsFinite(dto.TargetStandardDeviation) || dto.TargetStandardDeviation < MinTargetSd)
        {
            throw new ArgumentException($"Độ lệch chuẩn đích (Target SD) phải lớn hơn hoặc bằng {MinTargetSd}.", nameof(dto));
        }

        double maxAllowedSd = Math.Round(dto.TargetMean * MaxCvRatio, 4);
        if (dto.TargetStandardDeviation > maxAllowedSd)
        {
            throw new ArgumentException($"Độ lệch chuẩn đích (Target SD) không được vượt quá 30% Target Mean (tối đa {maxAllowedSd}) để đảm bảo dải ±3SD hợp lệ về mặt sinh học.", nameof(dto));
        }

        if (dto.ExpirationDate != default && dto.ExpirationDate.Date <= DateTime.UtcNow.Date)
        {
            throw new ArgumentException("Hạn sử dụng lô QC phải lớn hơn ngày hiện tại.", nameof(dto));
        }

        string normalizedLotNumber = dto.LotNumber.Trim().ToUpper();
        string normalizedAnalyte = dto.AnalyteName.Trim();
        string normalizedInstrument = (dto.InstrumentId ?? string.Empty).Trim();

        bool duplicateExists = _lots.Values.Any(l =>
            string.Equals(l.LotNumber, normalizedLotNumber, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(l.AnalyteName, normalizedAnalyte, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(l.InstrumentId, normalizedInstrument, StringComparison.OrdinalIgnoreCase));

        if (duplicateExists)
        {
            throw new ArgumentException($"Mã lô QC '{normalizedLotNumber}' cho chỉ số '{normalizedAnalyte}' đã tồn tại.", nameof(dto));
        }

        var lot = new QcLot
        {
            Id = $"LOT-{Guid.NewGuid().ToString("N")[..8].ToUpper()}",
            LotNumber = normalizedLotNumber,
            ControlName = (dto.ControlName ?? string.Empty).Trim(),
            AnalyteName = normalizedAnalyte,
            InstrumentId = normalizedInstrument,
            Manufacturer = (dto.Manufacturer ?? string.Empty).Trim(),
            Level = dto.Level,
            TargetMean = Math.Round(dto.TargetMean, 3),
            TargetStandardDeviation = Math.Round(dto.TargetStandardDeviation, 3),
            Unit = dto.Unit.Trim(),
            ExpirationDate = dto.ExpirationDate == default ? DateTime.UtcNow.AddMonths(12) : dto.ExpirationDate,
            IsActive = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = dto.CreatedBy ?? "KTV Trưởng Lab"
        };

        _lots[lot.Id] = lot;
        _runsByLot[lot.Id] = new List<QcRun>();
        await PersistLotToMongoAsync(lot, ct);

        _logger.LogInformation("Đã khởi tạo lô QC mới: {LotNumber} ({AnalyteName}) Mean={Mean}{Unit}, SD={SD}{Unit}.",
            lot.LotNumber, lot.AnalyteName, lot.TargetMean, lot.Unit, lot.TargetStandardDeviation, lot.Unit);

        return await Task.FromResult(MapLotToDto(lot));
    }

    /// <inheritdoc />
    public async Task<QcLotDto> UpdateLotAsync(string lotId, UpdateQcLotDto dto, CancellationToken ct = default)
    {
        if (!_lots.TryGetValue(lotId, out var lot))
        {
            throw new KeyNotFoundException($"Không tìm thấy lô QC với mã '{lotId}'.");
        }

        if (!string.IsNullOrWhiteSpace(dto.ControlName)) lot.ControlName = dto.ControlName.Trim();
        if (dto.TargetMean.HasValue && dto.TargetMean.Value > 0) lot.TargetMean = Math.Round(dto.TargetMean.Value, 3);
        if (dto.TargetStandardDeviation.HasValue && dto.TargetStandardDeviation.Value > 0) lot.TargetStandardDeviation = Math.Round(dto.TargetStandardDeviation.Value, 3);
        if (dto.ExpirationDate.HasValue) lot.ExpirationDate = dto.ExpirationDate.Value;
        if (dto.IsActive.HasValue) lot.IsActive = dto.IsActive.Value;
        await PersistLotToMongoAsync(lot, ct);

        return await Task.FromResult(MapLotToDto(lot));
    }

    /// <inheritdoc />
    public async Task<bool> ToggleLotStatusAsync(string lotId, CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        if (!_lots.TryGetValue(lotId, out var lot))
        {
            throw new KeyNotFoundException($"Không tìm thấy lô QC với mã '{lotId}'.");
        }

        lot.IsActive = !lot.IsActive;
        await PersistLotToMongoAsync(lot, ct);
        return await Task.FromResult(lot.IsActive);
    }

    /// <summary>
    /// Records an analytical IQC measurement run, validates analytical plausibility bounds (&le; &plusmn;10 SD),
    /// and evaluates Westgard multi-rules (1_2s, 1_3s, 2_2s, R_4s, 4_1s, 10_x).
    /// </summary>
    /// <param name="dto">QC run measurement payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Evaluation result including Z-score, violated Westgard rules, and analyzer lock state.</returns>
    public async Task<QcEvaluationResultDto> RecordRunAsync(RecordQcRunDto dto, CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        if (dto == null) throw new ArgumentNullException(nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.LotId)) throw new ArgumentException("Mã lô QC không được để trống.", nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.OperatorName)) throw new ArgumentException("Họ tên kỹ thuật viên vận hành không được để trống.", nameof(dto));

        if (!_lots.TryGetValue(dto.LotId, out var lot))
        {
            throw new KeyNotFoundException($"Không tìm thấy lô QC với mã '{dto.LotId}'.");
        }

        if (!double.IsFinite(dto.MeasuredValue) || dto.MeasuredValue < MinMeasuredValue || dto.MeasuredValue > MaxMeasuredValue)
        {
            throw new ArgumentException($"Giá trị đo nội kiểm QC phải nằm trong khoảng {MinMeasuredValue} đến {MaxMeasuredValue:N0}.", nameof(dto));
        }

        if (!lot.IsActive)
        {
            throw new InvalidOperationException($"Lô nội kiểm QC '{lot.LotNumber}' đang ở trạng thái ngừng hoạt động.");
        }

        if (lot.ExpirationDate != default && lot.ExpirationDate.Date < DateTime.UtcNow.Date)
        {
            throw new InvalidOperationException($"Lô nội kiểm QC '{lot.LotNumber}' đã quá hạn sử dụng ({lot.ExpirationDate:dd/MM/yyyy}).");
        }

        if (!double.IsFinite(lot.TargetStandardDeviation) || lot.TargetStandardDeviation <= 0)
        {
            throw new InvalidOperationException($"Độ lệch chuẩn đích (Target SD) của lô '{lot.LotNumber}' không hợp lệ.");
        }

        var runList = _runsByLot.GetOrAdd(dto.LotId, _ => new List<QcRun>());
        int nextRunNumber = runList.Count > 0 ? runList.Max(r => r.RunNumber) + 1 : 1;

        double zScore = Math.Round((dto.MeasuredValue - lot.TargetMean) / lot.TargetStandardDeviation, 2);
        if (Math.Abs(zScore) > MaxPlausibleAbsZScore)
        {
            double minPlausible = Math.Round(Math.Max(MinMeasuredValue, lot.TargetMean - MaxPlausibleAbsZScore * lot.TargetStandardDeviation), 3);
            double maxPlausible = Math.Round(Math.Min(MaxMeasuredValue, lot.TargetMean + MaxPlausibleAbsZScore * lot.TargetStandardDeviation), 3);
            throw new ArgumentException(
                $"Giá trị đo ({dto.MeasuredValue} {lot.Unit}, Z = {zScore}s) vượt ngưỡng hợp lý ±{MaxPlausibleAbsZScore} SD ({minPlausible} – {maxPlausible} {lot.Unit}). Vui lòng kiểm tra lại lỗi nhập liệu hoặc dấu thập phân.",
                nameof(dto));
        }

        var recentRuns = runList.OrderBy(r => r.RunNumber).ToList();

        var (status, violatedRules, isLocked, message) = EvaluateWestgardRules(zScore, recentRuns);

        var run = new QcRun
        {
            Id = $"QCRUN-{DateTime.UtcNow:yyyyMMddHHmmss}-{Random.Shared.Next(100, 999)}",
            LotId = dto.LotId,
            RunNumber = nextRunNumber,
            MeasuredValue = Math.Round(dto.MeasuredValue, 3),
            ZScore = zScore,
            EvaluatedAt = dto.Timestamp ?? DateTime.UtcNow,
            OperatorName = dto.OperatorName.Trim(),
            InstrumentId = dto.InstrumentId ?? lot.InstrumentId,
            Status = status,
            ViolatedRules = violatedRules,
            IsLocked = isLocked,
            CorrectiveAction = null
        };

        runList.Add(run);
        await PersistRunToMongoAsync(run, ct);

        if (isLocked)
        {
            _logger.LogWarning("BÁO ĐỘNG WESTGARD: Lô {LotNumber} ({Analyte}) vi phạm quy tắc {Rules}. Trạng thái: {Status}. Đã KHÓA máy phân tích {Instrument}.",
                lot.LotNumber, lot.AnalyteName, string.Join(", ", violatedRules), status, run.InstrumentId);
        }

        return await Task.FromResult(new QcEvaluationResultDto
        {
            RunId = run.Id,
            LotId = lot.Id,
            RunNumber = run.RunNumber,
            MeasuredValue = run.MeasuredValue,
            ZScore = run.ZScore,
            Status = run.StatusString,
            ViolatedRules = run.ViolatedRules,
            IsLocked = run.IsLocked,
            Message = message,
            EvaluatedAt = run.EvaluatedAt,
            InstrumentId = run.InstrumentId,
            AnalyteName = lot.AnalyteName,
            TargetMean = lot.TargetMean,
            TargetStandardDeviation = lot.TargetStandardDeviation,
            LowerLimit = Math.Round(lot.TargetMean - 2 * lot.TargetStandardDeviation, 3),
            UpperLimit = Math.Round(lot.TargetMean + 2 * lot.TargetStandardDeviation, 3),
            Unit = lot.Unit,
            OperatorName = run.OperatorName
        });
    }

    /// <inheritdoc />
    public async Task<LeveyJenningsChartDto> GetLeveyJenningsDataAsync(string lotId, CancellationToken ct = default)
    {
        if (!_lots.TryGetValue(lotId, out var lot))
        {
            throw new KeyNotFoundException($"Không tìm thấy lô QC với mã '{lotId}'.");
        }

        var runList = _runsByLot.TryGetValue(lotId, out var runs) ? runs : new List<QcRun>();
        var orderedRuns = runList.OrderBy(r => r.RunNumber).ToList();

        double mean = lot.TargetMean;
        double sd = lot.TargetStandardDeviation;

        var points = orderedRuns.Select(r => new LeveyJenningsDataPointDto
        {
            RunId = r.Id,
            RunNumber = r.RunNumber,
            Timestamp = r.EvaluatedAt,
            MeasuredValue = r.MeasuredValue,
            ZScore = r.ZScore,
            Status = r.StatusString,
            ViolatedRules = r.ViolatedRules,
            IsLocked = r.IsLocked,
            OperatorName = r.OperatorName,
            CorrectiveAction = r.CorrectiveAction
        }).ToList();

        int warnings = points.Count(p => p.Status == WestgardStatus.WARNING_1_2S.ToString());
        int rejections = points.Count(p => p.Status.StartsWith("REJECT"));
        bool inControl = orderedRuns.Count == 0 || !orderedRuns.Last().IsLocked;

        return await Task.FromResult(new LeveyJenningsChartDto
        {
            Lot = MapLotToDto(lot),
            Mean = mean,
            SD = sd,
            Plus1SD = Math.Round(mean + sd, 3),
            Plus2SD = Math.Round(mean + 2 * sd, 3),
            Plus3SD = Math.Round(mean + 3 * sd, 3),
            Minus1SD = Math.Round(mean - sd, 3),
            Minus2SD = Math.Round(mean - 2 * sd, 3),
            Minus3SD = Math.Round(mean - 3 * sd, 3),
            Points = points,
            IsInControl = inControl,
            TotalRuns = points.Count,
            WarningCount = warnings,
            RejectionCount = rejections
        });
    }

    /// <summary>
    /// Records Manager CAPA corrective action sign-off and unlocks a locked analyzer run (BR-098).
    /// Requires a non-empty operator name and at least 10 characters of corrective action notes.
    /// </summary>
    /// <param name="runId">QC run identifier.</param>
    /// <param name="dto">CAPA sign-off payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Updated <see cref="QcEvaluationResultDto"/> with IsLocked = false.</returns>
    public async Task<QcEvaluationResultDto> SignoffCorrectiveActionAsync(string runId, QcSignoffRequestDto dto, CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        if (dto == null) throw new ArgumentNullException(nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.OperatorName)) throw new ArgumentException("Họ tên nhân viên ký duyệt không được để trống.", nameof(dto));
        if (string.IsNullOrWhiteSpace(dto.CorrectiveAction) || dto.CorrectiveAction.Trim().Length < 10)
        {
            throw new ArgumentException("Ghi chú biện pháp khắc phục (CAPA) phải đạt tối thiểu 10 ký tự.", nameof(dto));
        }

        QcRun? targetRun = null;
        foreach (var list in _runsByLot.Values)
        {
            targetRun = list.FirstOrDefault(r => r.Id == runId);
            if (targetRun != null) break;
        }

        if (targetRun == null)
        {
            throw new KeyNotFoundException($"Không tìm thấy lần chạy QC với mã '{runId}'.");
        }

        targetRun.CorrectiveAction = dto.CorrectiveAction.Trim();
        targetRun.ResolvedAt = DateTime.UtcNow;
        targetRun.ResolvedBy = dto.OperatorName.Trim();
        targetRun.IsLocked = false;
        await PersistRunToMongoAsync(targetRun, ct);

        _logger.LogInformation("Đã ký duyệt khắc phục sự cố QC {RunId} bởi {Operator}: {Action}.",
            targetRun.Id, dto.OperatorName, dto.CorrectiveAction);

        return await Task.FromResult(new QcEvaluationResultDto
        {
            RunId = targetRun.Id,
            LotId = targetRun.LotId,
            RunNumber = targetRun.RunNumber,
            MeasuredValue = targetRun.MeasuredValue,
            ZScore = targetRun.ZScore,
            Status = targetRun.StatusString,
            ViolatedRules = targetRun.ViolatedRules,
            IsLocked = targetRun.IsLocked,
            Message = "Đã ký duyệt hành động khắc phục và mở khóa máy xét nghiệm thành công.",
            EvaluatedAt = targetRun.EvaluatedAt
        });
    }

    /// <inheritdoc />
    public async Task<QcDashboardSummaryDto> GetDashboardSummaryAsync(CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        var allLots = _lots.Values.Where(l => l.IsActive).ToList();
        var allRuns = _runsByLot.Values.SelectMany(r => r).ToList();

        var today = DateTime.UtcNow.Date;
        var todayRuns = allRuns.Where(r => r.EvaluatedAt.Date == today).ToList();

        int warnings = allRuns.Count(r => r.Status == WestgardStatus.WARNING_1_2S);
        int rejections = allRuns.Count(r => r.Status.ToString().StartsWith("REJECT"));
        int locked = allRuns.Count(r => r.IsLocked);

        double inControlRate = allRuns.Count > 0
            ? Math.Round((double)(allRuns.Count - rejections) / allRuns.Count * 100, 1)
            : 100.0;

        return await Task.FromResult(new QcDashboardSummaryDto
        {
            ActiveLotsCount = allLots.Count,
            RunsTodayCount = todayRuns.Count,
            InControlRate = inControlRate,
            ActiveWarningsCount = warnings,
            ActiveRejectionsCount = rejections,
            LockedAnalyzersCount = locked
        });
    }

    /// <inheritdoc />
    public async Task<List<QcEvaluationResultDto>> GetActiveQcFlagsAsync(CancellationToken ct = default)
    {
        await EnsureMongoLoadedAsync(ct);
        var allRuns = _runsByLot.Values.SelectMany(r => r)
            .Where(r => r.IsLocked || r.Status != WestgardStatus.PASS)
            .OrderByDescending(r => r.EvaluatedAt)
            .Take(50)
            .Select(r =>
            {
                _lots.TryGetValue(r.LotId, out var lot);
                double? mean = lot?.TargetMean;
                double? sd = lot?.TargetStandardDeviation;
                return new QcEvaluationResultDto
                {
                    RunId = r.Id,
                    LotId = r.LotId,
                    RunNumber = r.RunNumber,
                    MeasuredValue = r.MeasuredValue,
                    ZScore = r.ZScore,
                    Status = r.StatusString,
                    ViolatedRules = r.ViolatedRules,
                    IsLocked = r.IsLocked,
                    Message = r.IsLocked
                        ? $"Cảnh báo vi phạm Westgard {string.Join(", ", r.ViolatedRules)} - Máy đang bị khóa!"
                        : $"Cảnh báo Westgard {string.Join(", ", r.ViolatedRules)}.",
                    EvaluatedAt = r.EvaluatedAt,
                    InstrumentId = !string.IsNullOrWhiteSpace(r.InstrumentId) ? r.InstrumentId : lot?.InstrumentId,
                    AnalyteName = lot?.AnalyteName ?? r.LotId,
                    TargetMean = mean,
                    TargetStandardDeviation = sd,
                    LowerLimit = mean.HasValue && sd.HasValue ? Math.Round(mean.Value - 2 * sd.Value, 3) : null,
                    UpperLimit = mean.HasValue && sd.HasValue ? Math.Round(mean.Value + 2 * sd.Value, 3) : null,
                    Unit = lot?.Unit,
                    OperatorName = r.OperatorName
                };
            })
            .ToList();

        return await Task.FromResult(allRuns);
    }

    #region Westgard Multi-Rule Evaluation Algorithm

    /// <summary>
    /// Executes the multi-rule Westgard decision tree according to CLSI C24-A3:
    /// 1. 1_2s check: If |Z| &lt;= 2, PASS!
    /// 2. If |Z| &gt; 3: REJECT 1_3s (Random error).
    /// 3. If 2 consecutive |Z| &gt; 2 on same side: REJECT 2_2s (Systematic error).
    /// 4. If Range of 2 consecutive &gt;= 4: REJECT R_4s (Random error).
    /// 5. If 4 consecutive |Z| &gt; 1 on same side: REJECT 4_1s (Systematic error).
    /// 6. If 10 consecutive on same side of mean: REJECT 10_x (Systematic drift).
    /// 7. If only |Z| &gt; 2 with no compound rejection: WARNING 1_2s.
    /// </summary>
    private static (WestgardStatus Status, List<string> Rules, bool IsLocked, string Message) EvaluateWestgardRules(
        double zScore, List<QcRun> previousRuns)
    {
        var violatedRules = new List<string>();

        if (Math.Abs(zScore) <= 2.0)
        {
            var last3Sub2 = previousRuns.TakeLast(3).Select(r => r.ZScore).ToList();
            if (last3Sub2.Count == 3)
            {
                bool allPos1s = zScore > 1.0 && last3Sub2.All(z => z > 1.0);
                bool allNeg1s = zScore < -1.0 && last3Sub2.All(z => z < -1.0);
                if (allPos1s || allNeg1s)
                {
                    violatedRules.Add("4_1s");
                    return (WestgardStatus.REJECT_4_1S, violatedRules, true,
                        "Vi phạm quy tắc 4_1s: 4 lần đo liên tiếp vượt 1s về cùng một phía (Lỗi hệ thống / Systematic Error)!");
                }
            }

            var last9 = previousRuns.TakeLast(9).Select(r => r.ZScore).ToList();
            if (last9.Count == 9)
            {
                bool allPositive = zScore > 0 && last9.All(z => z > 0);
                bool allNegative = zScore < 0 && last9.All(z => z < 0);
                if (allPositive || allNegative)
                {
                    violatedRules.Add("10_x");
                    return (WestgardStatus.REJECT_10_X, violatedRules, true,
                        "Vi phạm quy tắc 10_x: 10 lần đo liên tiếp nằm cùng một phía của giá trị đích (Trôi dạt hệ thống / Systematic Drift)!");
                }
            }

            return (WestgardStatus.PASS, violatedRules, false, "Kết quả IQC đạt chuẩn (Trong dải +/- 2s). Máy sẵn sàng phân tích mẫu bệnh nhân.");
        }

        violatedRules.Add("1_2s");

        if (Math.Abs(zScore) > 3.0)
        {
            violatedRules.Add("1_3s");
            return (WestgardStatus.REJECT_1_3S, violatedRules, true,
                $"Vi phạm quy tắc 1_3s: Độ lệch {zScore:F2}s vượt ngưỡng 3 độ lệch chuẩn (Lỗi ngẫu nhiên nghiêm trọng / Random Error)!");
        }

        if (previousRuns.Count > 0)
        {
            var prev = previousRuns.Last();
            bool bothPositive = zScore > 2.0 && prev.ZScore > 2.0;
            bool bothNegative = zScore < -2.0 && prev.ZScore < -2.0;
            if (bothPositive || bothNegative)
            {
                violatedRules.Add("2_2s");
                return (WestgardStatus.REJECT_2_2S, violatedRules, true,
                    $"Vi phạm quy tắc 2_2s: 2 lần đo liên tiếp vượt 2s về cùng một phía ({prev.ZScore:F2}s và {zScore:F2}s) (Lỗi hệ thống / Systematic Error)!");
            }
        }

        if (previousRuns.Count > 0)
        {
            var prev = previousRuns.Last();
            double range = Math.Abs(zScore - prev.ZScore);
            if (range >= 4.0)
            {
                violatedRules.Add("R_4s");
                return (WestgardStatus.REJECT_R_4S, violatedRules, true,
                    $"Vi phạm quy tắc R_4s: Khoảng chênh lệch giữa 2 lần chạy liên tiếp ({prev.ZScore:F2}s và {zScore:F2}s) đạt {range:F2}s >= 4s (Lỗi ngẫu nhiên / Random Error)!");
            }
        }

        var last3 = previousRuns.TakeLast(3).Select(r => r.ZScore).ToList();
        if (last3.Count == 3)
        {
            bool allPos1s = zScore > 1.0 && last3.All(z => z > 1.0);
            bool allNeg1s = zScore < -1.0 && last3.All(z => z < -1.0);
            if (allPos1s || allNeg1s)
            {
                violatedRules.Add("4_1s");
                return (WestgardStatus.REJECT_4_1S, violatedRules, true,
                    "Vi phạm quy tắc 4_1s: 4 lần đo liên tiếp vượt 1s về cùng một phía (Lỗi hệ thống / Systematic Error)!");
            }
        }

        return (WestgardStatus.WARNING_1_2S, violatedRules, false,
            $"Cảnh báo quy tắc 1_2s: Kết quả đo lệch {zScore:F2}s (vượt dải 2s). Cần giám sát chặt chẽ các lượt chạy tiếp theo.");
    }

    #endregion

    #region Helpers & Seed Data

    private static QcLotDto MapLotToDto(QcLot lot)
    {
        var runs = _runsByLot.TryGetValue(lot.Id, out var list) ? list : new List<QcRun>();
        bool inControl = runs.Count == 0 || !runs.Last().IsLocked;

        return new QcLotDto
        {
            Id = lot.Id,
            LotNumber = lot.LotNumber,
            ControlName = lot.ControlName,
            AnalyteName = lot.AnalyteName,
            InstrumentId = lot.InstrumentId,
            Manufacturer = lot.Manufacturer,
            Level = lot.Level,
            TargetMean = lot.TargetMean,
            TargetStandardDeviation = lot.TargetStandardDeviation,
            Unit = lot.Unit,
            ExpirationDate = lot.ExpirationDate,
            IsActive = lot.IsActive,
            CreatedDate = lot.CreatedDate,
            CreatedBy = lot.CreatedBy,
            TotalRunsCount = runs.Count,
            IsInControl = inControl
        };
    }

    private static List<QcLot> InitializeSeedLots()
    {
        return new List<QcLot>
        {
            new()
            {
                Id = "LOT-GLU-01",
                LotNumber = "LOT-GLU-2026A",
                ControlName = "Liquid Assayed Multiqual (Normal)",
                AnalyteName = "Glucose",
                InstrumentId = "ROCHE-COBAS-C501",
                Manufacturer = "Bio-Rad Laboratories",
                Level = 1,
                TargetMean = 5.5,
                TargetStandardDeviation = 0.25,
                Unit = "mmol/L",
                ExpirationDate = DateTime.UtcNow.AddMonths(10),
                IsActive = true,
                CreatedDate = DateTime.UtcNow.AddDays(-30),
                CreatedBy = "KTV Trưởng Lab"
            },
            new()
            {
                Id = "LOT-CREA-02",
                LotNumber = "LOT-CREA-2026B",
                ControlName = "Liquid Assayed Multiqual (High)",
                AnalyteName = "Creatinine",
                InstrumentId = "ROCHE-COBAS-C501",
                Manufacturer = "Bio-Rad Laboratories",
                Level = 2,
                TargetMean = 250.0,
                TargetStandardDeviation = 12.0,
                Unit = "μmol/L",
                ExpirationDate = DateTime.UtcNow.AddMonths(8),
                IsActive = true,
                CreatedDate = DateTime.UtcNow.AddDays(-20),
                CreatedBy = "KTV Trưởng Lab"
            },
            new()
            {
                Id = "LOT-ALT-01",
                LotNumber = "LOT-ALT-2026A",
                ControlName = "Enzyme Control Level 1",
                AnalyteName = "ALT (SGPT)",
                InstrumentId = "BECKMAN-AU680",
                Manufacturer = "Randox Laboratories",
                Level = 1,
                TargetMean = 35.0,
                TargetStandardDeviation = 2.5,
                Unit = "U/L",
                ExpirationDate = DateTime.UtcNow.AddMonths(11),
                IsActive = true,
                CreatedDate = DateTime.UtcNow.AddDays(-15),
                CreatedBy = "KTV Trưởng Lab"
            }
        };
    }

    private static List<QcRun> InitializeSeedRuns()
    {
        var now = DateTime.UtcNow;
        var runs = new List<QcRun>();

        double[] gluValues = { 5.52, 5.48, 5.55, 5.42, 5.61, 5.50, 5.46, 5.58, 5.53, 5.47, 5.52, 5.51 };
        for (int i = 0; i < gluValues.Length; i++)
        {
            double val = gluValues[i];
            double z = Math.Round((val - 5.5) / 0.25, 2);
            runs.Add(new QcRun
            {
                Id = $"QCRUN-GLU-{i + 1:D3}",
                LotId = "LOT-GLU-01",
                RunNumber = i + 1,
                MeasuredValue = val,
                ZScore = z,
                EvaluatedAt = now.AddDays(-12 + i),
                OperatorName = "Nguyễn Tấn Phát",
                InstrumentId = "ROCHE-COBAS-C501",
                Status = WestgardStatus.PASS,
                ViolatedRules = new List<string>(),
                IsLocked = false
            });
        }

        double[] creaValues = { 248.0, 252.0, 255.0, 246.0, 276.0, 251.0 };
        for (int i = 0; i < creaValues.Length; i++)
        {
            double val = creaValues[i];
            double z = Math.Round((val - 250.0) / 12.0, 2);
            var status = Math.Abs(z) > 2.0 ? WestgardStatus.WARNING_1_2S : WestgardStatus.PASS;
            var rules = Math.Abs(z) > 2.0 ? new List<string> { "1_2s" } : new List<string>();

            runs.Add(new QcRun
            {
                Id = $"QCRUN-CREA-{i + 1:D3}",
                LotId = "LOT-CREA-02",
                RunNumber = i + 1,
                MeasuredValue = val,
                ZScore = z,
                EvaluatedAt = now.AddDays(-6 + i),
                OperatorName = "Nguyễn Tấn Phát",
                InstrumentId = "ROCHE-COBAS-C501",
                Status = status,
                ViolatedRules = rules,
                IsLocked = false
            });
        }

        return runs;
    }

    #endregion
}
