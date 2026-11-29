using System;
using System.ComponentModel.DataAnnotations;

namespace BMS.Application.DTOs.QC
{
    /// <summary>
    /// Data transfer object for creating a new Quality Control flag.
    /// </summary>
    public class CreateQcFlagDto : IValidatableObject
    {
        public string? FlagCode { get; set; }

        [Required]
        public string AnalyzerId { get; set; } = null!;

        [Required]
        public string AnalyzerName { get; set; } = null!;

        [Required]
        public string Parameter { get; set; } = null!;

        public string RuleType { get; set; } = "Threshold_Out_Of_Bounds";
        public string Severity { get; set; } = "HIGH";
        public string Status { get; set; } = "ACTIVE";
        public decimal ObservedValue { get; set; }
        public decimal TargetValue { get; set; }
        public decimal LowerLimit { get; set; }
        public decimal UpperLimit { get; set; }
        public string Unit { get; set; } = "";
        public string? SampleBarcode { get; set; }
        public string? TriggeredBy { get; set; }
        public string? ResolutionNotes { get; set; }

        public System.Collections.Generic.IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (ObservedValue <= 0)
                yield return new ValidationResult("Giá trị quan sát QC (ObservedValue) phải lớn hơn 0.", new[] { nameof(ObservedValue) });
            if (TargetValue <= 0)
                yield return new ValidationResult("Giá trị đích QC (TargetValue) phải lớn hơn 0.", new[] { nameof(TargetValue) });
            if (LowerLimit < 0 || UpperLimit <= 0 || LowerLimit >= UpperLimit)
                yield return new ValidationResult("Giới hạn dưới (LowerLimit) phải không âm và nhỏ hơn giới hạn trên (UpperLimit).", new[] { nameof(LowerLimit), nameof(UpperLimit) });
        }
    }

    /// <summary>
    /// Data transfer object for updating status, severity, or resolution details of an existing QC flag.
    /// </summary>
    public class UpdateQcFlagDto
    {
        public string? Status { get; set; }
        public string? Severity { get; set; }
        public string? ResolutionNotes { get; set; }
        public string? ResolvedBy { get; set; }
        public decimal? ObservedValue { get; set; }
        public decimal? TargetValue { get; set; }
        public decimal? LowerLimit { get; set; }
        public decimal? UpperLimit { get; set; }
    }

    /// <summary>QC flag counters computed by the database.</summary>
    public sealed record QcFlagStatisticsDto(long TotalFlags, long ActiveFlags, long InvestigatingFlags, long ResolvedFlags, long CriticalFlags);
}
