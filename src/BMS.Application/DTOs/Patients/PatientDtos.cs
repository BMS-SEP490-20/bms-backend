using System.ComponentModel.DataAnnotations;

namespace BMS.Application.DTOs.Patients;

public sealed class PatientVitalsDto : IValidatableObject
{
    [Range(30, 250, ErrorMessage = "Chiều cao phải từ 30 đến 250 cm.")]
    public double? HeightCm { get; set; }

    [Range(1.0, 300.0, ErrorMessage = "Cân nặng phải từ 1.0 đến 300.0 kg.")]
    public double? WeightKg { get; set; }

    [StringLength(30)]
    public string? BloodPressure { get; set; }

    [Range(30, 250, ErrorMessage = "Nhịp tim phải từ 30 đến 250 bpm.")]
    public int? HeartRateBpm { get; set; }

    [Range(34.0, 43.0, ErrorMessage = "Nhiệt độ cơ thể phải từ 34.0 đến 43.0 °C.")]
    public double? TemperatureC { get; set; }

    [Range(50, 100, ErrorMessage = "SpO2 phải từ 50 đến 100%.")]
    public int? Spo2Percent { get; set; }

    [Range(6, 60, ErrorMessage = "Nhịp thở phải từ 6 đến 60 lần/phút.")]
    public int? RespiratoryRate { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(BloodPressure))
        {
            var match = System.Text.RegularExpressions.Regex.Match(BloodPressure.Trim(), @"^(\d{2,3})\s*/\s*(\d{2,3})$");
            if (!match.Success)
            {
                yield return new ValidationResult("Huyết áp phải theo định dạng Tâm thu/Tâm trương (ví dụ: 120/80).", [nameof(BloodPressure)]);
            }
            else
            {
                var sys = int.Parse(match.Groups[1].Value);
                var dia = int.Parse(match.Groups[2].Value);
                if (sys is < 60 or > 260)
                    yield return new ValidationResult("Huyết áp tâm thu phải từ 60 đến 260 mmHg.", [nameof(BloodPressure)]);
                if (dia is < 35 or > 150)
                    yield return new ValidationResult("Huyết áp tâm trương phải từ 35 đến 150 mmHg.", [nameof(BloodPressure)]);
                if (sys < dia + 15)
                    yield return new ValidationResult("Huyết áp tâm thu phải lớn hơn tâm trương tối thiểu 15 mmHg.", [nameof(BloodPressure)]);
            }
        }

        if (HeightCm is > 0 && WeightKg is > 0)
        {
            var hM = HeightCm.Value / 100.0;
            var bmi = WeightKg.Value / (hM * hM);
            if (bmi is < 8.0 or > 80.0)
            {
                yield return new ValidationResult($"Chỉ số BMI ({bmi:0.1}) không hợp lý về mặt sinh học (8.0 – 80.0). Vui lòng kiểm tra lại chiều cao và cân nặng.", [nameof(HeightCm), nameof(WeightKg)]);
            }
        }
    }
}

public sealed class PatientDependentDto
{
    public string DependentId { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public DateTime? DateOfBirth { get; set; }
    public string Gender { get; set; } = "Unspecified";
    public string Relationship { get; set; } = string.Empty;
    public string? IdentityNumber { get; set; }
}

/// <summary>
/// Request payload for creating a walk-in / guest patient profile (Create Guest Profile use case).
/// </summary>
public sealed class CreateGuestProfileRequest : IValidatableObject
{
    private static readonly HashSet<string> ValidGenders = new(StringComparer.OrdinalIgnoreCase)
        { "Male", "Female", "Other", "Unspecified" };

    private static readonly HashSet<string> ValidBloodTypes = new(StringComparer.OrdinalIgnoreCase)
        { "A+", "A-", "B+", "B-", "AB+", "AB-", "O+", "O-", "A", "B", "AB", "O", "Unknown" };

    [Required(ErrorMessage = "Họ và tên bệnh nhân là bắt buộc.")]
    [StringLength(150, MinimumLength = 2, ErrorMessage = "Họ và tên phải từ 2 đến 150 ký tự.")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Ngày sinh của bệnh nhân là bắt buộc.")]
    public DateTime? DateOfBirth { get; set; }

    [Required(ErrorMessage = "Giới tính sinh học là bắt buộc (Male, Female, Other).")]
    [StringLength(20)]
    public string Gender { get; set; } = "Unspecified";

    [Required(ErrorMessage = "Số điện thoại liên hệ là bắt buộc.")]
    [RegularExpression(@"^0[35789][0-9]{8}$", ErrorMessage = "Số điện thoại phải gồm 10 chữ số, bắt đầu bằng 03, 05, 07, 08 hoặc 09.")]
    public string PhoneNumber { get; set; } = string.Empty;

    [EmailAddress(ErrorMessage = "Địa chỉ email không hợp lệ.")]
    [StringLength(150)]
    public string? Email { get; set; }

    /// <summary>Số CCCD (12 chữ số) hoặc CMND (9 chữ số). Tuỳ chọn với trẻ em/khách vãng lai chưa có CCCD.</summary>
    [RegularExpression(@"^[0-9]{12}$", ErrorMessage = "Số CCCD phải gồm đúng 12 chữ số.")]
    public string? IdentityNumber { get; set; }

    [StringLength(500, ErrorMessage = "Địa chỉ tối đa 500 ký tự.")]
    public string? Address { get; set; }

    [StringLength(15)]
    public string? BloodType { get; set; }

    [StringLength(150)]
    public string? EmergencyContactName { get; set; }

    [RegularExpression(@"^(\+84|0)[0-9]{8,10}$", ErrorMessage = "Số điện thoại khẩn cấp không hợp lệ.")]
    public string? EmergencyContactPhone { get; set; }

    [StringLength(2000)]
    public string? MedicalHistory { get; set; }

    public List<string>? Allergies { get; set; }

    public PatientVitalsDto? Vitals { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (DateOfBirth is { } dob)
        {
            var dobUtc = dob.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dob, DateTimeKind.Utc) : dob.ToUniversalTime();
            var today = DateTime.UtcNow.Date;
            if (dobUtc.Date >= today)
            {
                yield return new ValidationResult("Ngày sinh không được ở ngày hiện tại hoặc tương lai.", [nameof(DateOfBirth)]);
            }
            else if (dobUtc.Date > today.AddYears(-18))
            {
                yield return new ValidationResult("Người đăng ký / bệnh nhân phải đủ từ 18 tuổi trở lên tính đến hiện tại.", [nameof(DateOfBirth)]);
            }
            else if (dobUtc < DateTime.UtcNow.AddYears(-130) || dobUtc.Year < 1900)
            {
                yield return new ValidationResult("Ngày sinh không hợp lệ (tuổi tối đa 130 năm).", [nameof(DateOfBirth)]);
            }
        }

        if (!string.IsNullOrWhiteSpace(Gender) && !ValidGenders.Contains(Gender.Trim()))
        {
            yield return new ValidationResult("Giới tính chỉ nhận một trong các giá trị: Male, Female, Other.", [nameof(Gender)]);
        }

        if (!string.IsNullOrWhiteSpace(BloodType) && !ValidBloodTypes.Contains(BloodType.Trim()))
        {
            yield return new ValidationResult("Nhóm máu không hợp lệ (A+, A-, B+, B-, AB+, AB-, O+, O-, Unknown).", [nameof(BloodType)]);
        }
    }
}

/// <summary>
/// Query parameters for searching and filtering patient records.
/// </summary>
public sealed class PatientSearchRequest
{
    [StringLength(100)]
    public string? Search { get; set; }

    [StringLength(100)]
    public string? Keyword { get; set; }

    [StringLength(20)]
    public string? Gender { get; set; }

    [StringLength(15)]
    public string? BloodType { get; set; }

    public bool? IsGuest { get; set; }

    [Range(1, int.MaxValue)]
    public int Page { get; set; } = 1;

    [Range(1, 100)]
    public int PageSize { get; set; } = 20;

    public string? EffectiveKeyword =>
        !string.IsNullOrWhiteSpace(Keyword) ? Keyword.Trim() :
        !string.IsNullOrWhiteSpace(Search) ? Search.Trim() : null;
}

public sealed class PatientAppointmentSummaryDto
{
    public string AppointmentId { get; set; } = string.Empty;
    public DateTime? AppointmentDate { get; set; }
    public string? Type { get; set; }
    public string? TimeSlot { get; set; }
    public string? Status { get; set; }
    public decimal? TotalAmount { get; set; }
    public string? PaymentStatus { get; set; }
    public string? ServicePackageName { get; set; }
    public IReadOnlyList<string> TestPackages { get; set; } = Array.Empty<string>();
}

public sealed class PatientMedicalRecordSummaryDto
{
    public string RecordId { get; set; } = string.Empty;
    public string? AppointmentId { get; set; }
    public string? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public string? Symptoms { get; set; }
    public string? Diagnosis { get; set; }
    public string? DoctorNotes { get; set; }
    public string? ClinicalNotes { get; set; }
    public string? Recommendations { get; set; }
    public DateTime? VisitDate { get; set; }
    public DateTime? CreatedAt { get; set; }
}

/// <summary>
/// Comprehensive patient demographic, identity, clinical vitals, and history response (View Patient Information use case).
/// </summary>
public sealed class PatientInformationDto
{
    public string Id { get; set; } = string.Empty;
    public string PatientCode { get; set; } = string.Empty;
    public string? AccountId { get; set; }
    public string? PortalUsername { get; set; }
    public string? TemporaryPassword { get; set; }
    public bool AccountAutoCreated { get; set; }
    public bool IsGuest { get; set; }
    public string ProfileType => IsGuest ? "Guest" : "Registered";
    public string FullName { get; set; } = string.Empty;
    public DateTime? DateOfBirth { get; set; }
    public int? Age { get; set; }
    public string Gender { get; set; } = "Unspecified";
    public string? PhoneNumber { get; set; }
    public string? Email { get; set; }
    public string? IdentityNumber { get; set; }
    public string? Address { get; set; }
    public string? BloodType { get; set; }
    public string? EmergencyContactName { get; set; }
    public string? EmergencyContactPhone { get; set; }
    public string? EmergencyContactRelationship { get; set; }
    public string? CurrentMedications { get; set; }
    public string? CoagulationDisorders { get; set; }
    public bool IsProfileComplete { get; set; }
    public string? MedicalHistory { get; set; }
    public IReadOnlyList<string> Allergies { get; set; } = Array.Empty<string>();
    public PatientVitalsDto? Vitals { get; set; }
    public IReadOnlyList<PatientDependentDto> Dependents { get; set; } = Array.Empty<PatientDependentDto>();
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public IReadOnlyList<PatientAppointmentSummaryDto> RecentAppointments { get; set; } = Array.Empty<PatientAppointmentSummaryDto>();
    public IReadOnlyList<PatientMedicalRecordSummaryDto> RecentMedicalRecords { get; set; } = Array.Empty<PatientMedicalRecordSummaryDto>();
}

/// <summary>
/// Request payload for updating the patient's clinical medical profile according to laboratory standards.
/// </summary>
public sealed class UpdatePatientProfileRequest : IValidatableObject
{
    [Required(ErrorMessage = "Họ và tên bệnh nhân là bắt buộc.")]
    [StringLength(150, MinimumLength = 2, ErrorMessage = "Họ và tên phải từ 2 đến 150 ký tự.")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Ngày sinh là bắt buộc.")]
    public DateTime? DateOfBirth { get; set; }

    [Required(ErrorMessage = "Giới tính là bắt buộc.")]
    public string Gender { get; set; } = "Male";

    [Required(ErrorMessage = "Số điện thoại liên hệ là bắt buộc.")]
    public string PhoneNumber { get; set; } = string.Empty;

    public string? Email { get; set; }

    [Required(ErrorMessage = "Số CCCD (12 số) là bắt buộc.")]
    [RegularExpression(@"^[0-9]{12}$", ErrorMessage = "Số CCCD phải gồm đúng 12 chữ số.")]
    public string IdentityNumber { get; set; } = string.Empty;

    public string? Address { get; set; }

    [Required(ErrorMessage = "Nhóm máu (ABO / Rh) là bắt buộc đối với hồ sơ xét nghiệm máu.")]
    public string BloodType { get; set; } = string.Empty;

    public PatientVitalsDto? Vitals { get; set; }

    public string? MedicalHistory { get; set; }

    public string? CoagulationDisorders { get; set; }

    public string? CurrentMedications { get; set; }

    public List<string>? Allergies { get; set; }

    [Required(ErrorMessage = "Họ tên người liên hệ khẩn cấp là bắt buộc.")]
    public string EmergencyContactName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Số điện thoại người liên hệ khẩn cấp là bắt buộc.")]
    public string EmergencyContactPhone { get; set; } = string.Empty;

    public string? EmergencyContactRelationship { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (DateOfBirth is { } dob)
        {
            var dobDate = (dob.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dob, DateTimeKind.Utc) : dob.ToUniversalTime()).Date;
            var today = DateTime.UtcNow.Date;
            if (dobDate >= today)
            {
                yield return new ValidationResult("Ngày sinh không được ở ngày hiện tại hoặc tương lai.", [nameof(DateOfBirth)]);
            }
            else if (dobDate > today.AddYears(-18))
            {
                yield return new ValidationResult("Chủ tài khoản bệnh nhân phải đủ từ 18 tuổi trở lên tính đến hiện tại.", [nameof(DateOfBirth)]);
            }
            else if (dobDate < today.AddYears(-130) || dobDate.Year < 1900)
            {
                yield return new ValidationResult("Ngày sinh không hợp lệ (tuổi tối đa 130 năm).", [nameof(DateOfBirth)]);
            }
        }
    }
}
