using BMS.Application.DTOs.Laboratory;
using BMS.Application.DTOs.Roles;
using BMS.Application.Interfaces;
using BMS.Core.Entities;
using BMS.Core.Interfaces;

namespace BMS.Application.Services;

/// <summary>
/// Business service implementing laboratory test parameter management and clinical range validation (UC18).
/// Conforms to: ISO 15189:2022 & Decision 2429/QD-BYT.
/// </summary>
public class TestCriterionService : ITestCriterionService
{
    private readonly BMS.Core.Interfaces.ITestCriterionRepository _repository;

    public TestCriterionService(BMS.Core.Interfaces.ITestCriterionRepository repository)
    {
        _repository = repository;
    }

    public async Task<PagedResult<TestCriterionResponseDto>> GetCriteriaPagedAsync(
        TestCriterionQueryParameters parameters,
        CancellationToken ct = default)
    {
        await _repository.EnsureDefaultCriteriaSeededAsync(ct);

        var (items, total) = await _repository.GetPagedAsync(
            parameters.Page,
            parameters.PageSize,
            parameters.Search,
            parameters.Category,
            parameters.IsActive,
            ct);

        return new PagedResult<TestCriterionResponseDto>
        {
            CurrentPage = parameters.Page,
            PageSize = parameters.PageSize,
            TotalCount = total,
            Items = items.Select(MapToDto).ToList()
        };
    }

    public async Task<TestCriterionResponseDto?> GetCriterionByIdAsync(string id, CancellationToken ct = default)
    {
        var entity = await _repository.GetByIdAsync(id, ct);
        return entity == null ? null : MapToDto(entity);
    }

    public async Task<(bool Success, string Message, TestCriterionResponseDto? Data)> CreateCriterionAsync(
        CreateTestCriterionDto dto,
        CancellationToken ct = default)
    {
        var normalizedCode = dto.CriterionCode.Trim().ToUpperInvariant();

        var existing = await _repository.GetByCodeAsync(normalizedCode, ct);
        if (existing != null)
        {
            return (false, $"Test criterion code '{normalizedCode}' already exists in laboratory master data.", null);
        }

        var validation = ValidateClinicalRanges(dto.ValueType, dto.NormalMin, dto.NormalMax, dto.PanicLow, dto.PanicHigh);
        if (!validation.IsValid)
        {
            return (false, validation.Message, null);
        }

        var newEntity = new TestCriterionEntity
        {
            CriterionCode = normalizedCode,
            CriterionName = dto.CriterionName.Trim(),
            EnglishName = dto.EnglishName.Trim(),
            Category = dto.Category.Trim(),
            Unit = dto.Unit.Trim(),
            ValueType = dto.ValueType,
            NormalMin = dto.NormalMin,
            NormalMax = dto.NormalMax,
            NormalText = dto.NormalText?.Trim(),
            PanicLow = dto.PanicLow,
            PanicHigh = dto.PanicHigh,
            IsActive = dto.IsActive,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _repository.CreateAsync(newEntity, ct);
        return (true, "Test criterion created successfully.", MapToDto(newEntity));
    }

    public async Task<(bool Success, string Message, TestCriterionResponseDto? Data)> UpdateCriterionAsync(
        string id,
        UpdateTestCriterionDto dto,
        CancellationToken ct = default)
    {
        var entity = await _repository.GetByIdAsync(id, ct);
        if (entity == null)
        {
            return (false, "Test criterion not found.", null);
        }

        var validation = ValidateClinicalRanges(dto.ValueType, dto.NormalMin, dto.NormalMax, dto.PanicLow, dto.PanicHigh);
        if (!validation.IsValid)
        {
            return (false, validation.Message, null);
        }

        entity.CriterionName = dto.CriterionName.Trim();
        entity.EnglishName = dto.EnglishName.Trim();
        entity.Category = dto.Category.Trim();
        entity.Unit = dto.Unit.Trim();
        entity.ValueType = dto.ValueType;
        entity.NormalMin = dto.NormalMin;
        entity.NormalMax = dto.NormalMax;
        entity.NormalText = dto.NormalText?.Trim();
        entity.PanicLow = dto.PanicLow;
        entity.PanicHigh = dto.PanicHigh;
        entity.IsActive = dto.IsActive;
        entity.UpdatedAt = DateTime.UtcNow;

        await _repository.UpdateAsync(entity, ct);
        return (true, "Test criterion updated successfully.", MapToDto(entity));
    }

    public async Task<(bool Success, string Message)> DeactivateCriterionAsync(string id, CancellationToken ct = default)
    {
        var entity = await _repository.GetByIdAsync(id, ct);
        if (entity == null)
        {
            return (false, "Test criterion not found.");
        }

        try
        {
            await _repository.DeactivateAsync(id, ct);
            return (true, "Test criterion has been safely deactivated (historical test results preserved).");
        }
        catch (BMS.Core.Exceptions.AppException ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Validates biological and panic range inequalities: PanicLow &lt; NormalMin &lt; NormalMax &lt; PanicHigh.
    /// </summary>
    private static (bool IsValid, string Message) ValidateClinicalRanges(
        string? valueType,
        double? normalMin,
        double? normalMax,
        double? panicLow,
        double? panicHigh)
    {
        if (string.Equals(valueType, "Numeric", StringComparison.OrdinalIgnoreCase) &&
            !normalMin.HasValue && !normalMax.HasValue)
        {
            return (false, "Chỉ số định lượng bắt buộc phải có ít nhất một cận tham chiếu bình thường (NormalMin hoặc NormalMax).");
        }

        if ((normalMin.HasValue && (!double.IsFinite(normalMin.Value) || normalMin.Value < 0)) ||
            (normalMax.HasValue && (!double.IsFinite(normalMax.Value) || normalMax.Value < 0)) ||
            (panicLow.HasValue && (!double.IsFinite(panicLow.Value) || panicLow.Value < 0)) ||
            (panicHigh.HasValue && (!double.IsFinite(panicHigh.Value) || panicHigh.Value < 0)))
        {
            return (false, "Các cận tham chiếu lâm sàng và ngưỡng nguy kịch phải là số hữu hạn không âm (>= 0).");
        }

        if (normalMin.HasValue && normalMax.HasValue && normalMin.Value >= normalMax.Value)
        {
            return (false, $"Cận dưới bình thường ({normalMin}) phải nhỏ hơn hoàn toàn cận trên ({normalMax}).");
        }

        if (panicLow.HasValue && normalMin.HasValue && panicLow.Value >= normalMin.Value)
        {
            return (false, $"Ngưỡng nguy kịch dưới ({panicLow}) phải nhỏ hơn hoàn toàn cận dưới bình thường ({normalMin}).");
        }

        if (panicHigh.HasValue && normalMax.HasValue && panicHigh.Value <= normalMax.Value)
        {
            return (false, $"Ngưỡng nguy kịch trên ({panicHigh}) phải lớn hơn hoàn toàn cận trên bình thường ({normalMax}).");
        }

        if (panicLow.HasValue && panicHigh.HasValue && panicLow.Value >= panicHigh.Value)
        {
            return (false, $"Ngưỡng nguy kịch dưới ({panicLow}) phải nhỏ hơn ngưỡng nguy kịch trên ({panicHigh}).");
        }

        return (true, string.Empty);
    }

    private static TestCriterionResponseDto MapToDto(TestCriterionEntity entity)
    {
        string normalRangeStr;
        if (entity.ValueType == "Qualitative")
        {
            normalRangeStr = entity.NormalText ?? "Âm tính (Negative)";
        }
        else if (entity.NormalMin.HasValue && entity.NormalMax.HasValue)
        {
            normalRangeStr = $"{entity.NormalMin.Value:F1} - {entity.NormalMax.Value:F1}";
        }
        else if (entity.NormalMax.HasValue)
        {
            normalRangeStr = $"< {entity.NormalMax.Value:F1}";
        }
        else
        {
            normalRangeStr = "Standard";
        }

        string panicRangeStr = "N/A";
        if (entity.PanicLow.HasValue && entity.PanicHigh.HasValue)
        {
            panicRangeStr = $"< {entity.PanicLow.Value:F1} | > {entity.PanicHigh.Value:F1}";
        }
        else if (entity.PanicHigh.HasValue)
        {
            panicRangeStr = $"> {entity.PanicHigh.Value:F1}";
        }
        else if (entity.PanicLow.HasValue)
        {
            panicRangeStr = $"< {entity.PanicLow.Value:F1}";
        }

        return new TestCriterionResponseDto
        {
            Id = entity.Id,
            CriterionCode = entity.CriterionCode,
            CriterionName = entity.CriterionName,
            EnglishName = entity.EnglishName,
            Category = entity.Category,
            Unit = entity.Unit,
            ValueType = entity.ValueType,
            NormalMin = entity.NormalMin,
            NormalMax = entity.NormalMax,
            NormalText = entity.NormalText,
            FormattedNormalRange = normalRangeStr,
            PanicLow = entity.PanicLow,
            PanicHigh = entity.PanicHigh,
            FormattedPanicRange = panicRangeStr,
            IsActive = entity.IsActive,
            CreatedAt = entity.CreatedAt.ToString("dd/MM/yyyy"),
            UpdatedAt = entity.UpdatedAt.ToString("dd/MM/yyyy")
        };
    }
}
