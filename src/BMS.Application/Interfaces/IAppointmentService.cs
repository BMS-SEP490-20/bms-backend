using BMS.Application.DTOs.Appointment;
using BMS.Application.DTOs.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BMS.Application.Interfaces
{
    /// <summary>
    /// Service contract governing clinical appointment booking, slot availability lookup,
    /// role-scoped filtering, and appointment lifecycle management (UC37, UC40–UC43).
    /// </summary>
    /// <remarks>
    /// Enforces shift capacity limits (maximum 5 patients per 30-minute slot via <c>doctor_shifts.MaxPatients</c>),
    /// prevents double-booking of active patient visits, and isolates patient-level reads by owner identity.
    /// </remarks>
    public interface IAppointmentService
    {
        /// <summary>
        /// Books a new clinical or blood-testing appointment for the authenticated patient or walk-in flow,
        /// validating shift availability, slot capacity, and active service package pricing.
        /// </summary>
        /// <param name="request">Appointment payload specifying patient, doctor/shift, date, slot, and selected package.</param>
        /// <param name="currentUserId">Authenticated caller account ID used for ownership binding and audit trail.</param>
        /// <param name="ct">Token used to cancel the asynchronous booking workflow.</param>
        /// <returns>A <see cref="BookAppointmentResponse"/> containing the generated appointment code, slot, and payment status.</returns>
        Task<BookAppointmentResponse> BookAsync(
            BookAppointmentRequest request,
            string currentUserId,
            CancellationToken ct = default);

        /// <summary>
        /// Computes remaining bookable 30-minute time slots for a specific doctor on a given clinic date,
        /// taking into account approved duty shifts and existing non-cancelled bookings.
        /// </summary>
        /// <param name="doctorId">Target physician account or profile identifier.</param>
        /// <param name="date">Target clinic visit date (evaluated in clinic local date).</param>
        /// <param name="ct">Token used to cancel the asynchronous query.</param>
        /// <returns>An <see cref="AvailableSlotsResponse"/> listing each slot with remaining capacity and availability flags.</returns>
        Task<AvailableSlotsResponse> GetAvailableSlotsAsync(
            string doctorId,
            DateTime date,
            CancellationToken ct = default);

        /// <summary>
        /// Retrieves the list of physicians who have active, approved duty shifts on the requested clinic date.
        /// </summary>
        /// <param name="date">Target clinic visit date.</param>
        /// <param name="specialty">Optional clinical specialty filter.</param>
        /// <param name="ct">Token used to cancel the asynchronous query.</param>
        /// <returns>List of <see cref="DoctorOptionDto"/> entries eligible for appointment booking.</returns>
        Task<List<DoctorOptionDto>> GetAvailableDoctorsAsync(
            DateTime date,
            string? specialty = null,
            CancellationToken ct = default);

        /// <summary>
        /// Retrieves a booking summary by its appointment identifier or business appointment code.
        /// </summary>
        /// <param name="appointmentId">Appointment document ID or business code (e.g., <c>APT-261209-0001</c>).</param>
        /// <param name="ct">Token used to cancel the asynchronous lookup.</param>
        /// <returns>The <see cref="BookAppointmentResponse"/> if found; otherwise <c>null</c>.</returns>
        Task<BookAppointmentResponse?> GetByIdAsync(string appointmentId, CancellationToken ct = default);

        /// <summary>
        /// Queries appointments using multi-criteria filters (keyword, status, date range, pagination)
        /// while enforcing role-based visibility boundaries.
        /// </summary>
        /// <param name="filter">Filter and pagination criteria.</param>
        /// <param name="currentUserId">Authenticated user ID used to restrict Patient/Doctor views to owned records.</param>
        /// <param name="currentUserRole">Authenticated user role governing whether clinic-wide appointments are visible.</param>
        /// <param name="ct">Token used to cancel the asynchronous query.</param>
        /// <returns>A paginated <see cref="PagedResult{T}"/> of <see cref="AppointmentReadDto"/> records.</returns>
        Task<PagedResult<AppointmentReadDto>> GetFilteredAsync(
            AppointmentFilterRequest filter,
            string? currentUserId,
            string? currentUserRole,
            CancellationToken ct = default);

        /// <summary>
        /// Retrieves all appointment records for administrative or operational overview screens.
        /// </summary>
        /// <param name="ct">Token used to cancel the asynchronous query.</param>
        /// <returns>Collection of <see cref="AppointmentReadDto"/> records.</returns>
        Task<IEnumerable<AppointmentReadDto>> GetAllAsync(CancellationToken ct = default);

        /// <summary>
        /// Loads full appointment details including patient, doctor, room, and payment metadata.
        /// </summary>
        /// <param name="id">Appointment document ID (stored as String in MongoDB).</param>
        /// <param name="ct">Token used to cancel the asynchronous lookup.</param>
        /// <returns>The <see cref="AppointmentReadDto"/> if found; otherwise <c>null</c>.</returns>
        Task<AppointmentReadDto?> GetDetailByIdAsync(string id, CancellationToken ct = default);

        /// <summary>
        /// Creates a staff-initiated appointment record (e.g., counter or walk-in registration).
        /// </summary>
        /// <param name="dto">Validated appointment creation payload.</param>
        /// <param name="ct">Token used to cancel the asynchronous operation.</param>
        /// <returns>The newly persisted <see cref="AppointmentReadDto"/>.</returns>
        Task<AppointmentReadDto> CreateAsync(AppointmentCreateDto dto, CancellationToken ct = default);

        /// <summary>
        /// Updates mutable scheduling fields or status on an existing appointment.
        /// </summary>
        /// <param name="id">Target appointment document ID.</param>
        /// <param name="dto">Updated appointment attributes.</param>
        /// <param name="ct">Token used to cancel the asynchronous update.</param>
        /// <returns><c>true</c> if the appointment was found and updated; otherwise <c>false</c>.</returns>
        Task<bool> UpdateAsync(string id, AppointmentUpdateDto dto, CancellationToken ct = default);

        /// <summary>
        /// Cancels or removes an appointment record when permitted by workflow state rules.
        /// </summary>
        /// <param name="id">Target appointment document ID.</param>
        /// <param name="ct">Token used to cancel the asynchronous deletion.</param>
        /// <returns><c>true</c> if the appointment was deleted; otherwise <c>false</c>.</returns>
        Task<bool> DeleteAsync(string id, CancellationToken ct = default);

        /// <summary>
        /// Retrieves the complete appointment history belonging to a specific patient profile.
        /// </summary>
        /// <param name="patientId">Patient document ID or business patient code.</param>
        /// <param name="ct">Token used to cancel the asynchronous query.</param>
        /// <returns>Collection of <see cref="AppointmentReadDto"/> records for the patient.</returns>
        Task<IEnumerable<AppointmentReadDto>> GetByPatientIdAsync(string patientId, CancellationToken ct = default);
    }
}
