using System.Globalization;
using AutoMapper;
using Backend.DTOs.Appointments.Requests;
using Backend.DTOs.Appointments.Responses;
using Backend.DTOs.Emails;
using Backend.DTOs.Offices.Responses;
using Backend.DTOs.Patients.Responses;
using Backend.DTOs.Payments.Responses;
using Backend.Services.Payments;
using Backend.Exceptions.BadRequest;
using Backend.Exceptions.Conflict;
using Backend.Exceptions.NotFound;
using Backend.Exceptions.Unauthorized;
using Backend.Helpers;
using Backend.Repositories.Appointments;
using Backend.Services.Appointments.VideoCalls;
using Backend.Services.CurrentUser;
using Backend.Services.Bird;
using Backend.Services.Offices;
using Backend.Services.Patients;
using Backend.Services.Users;
using Backend.DTOs.Users.Responses;
using FluentValidation;

namespace Backend.Services.Appointments;

public class AppointmentService(
    IAppointmentRepository appointmentRepository,
    IPatientService patientService,
    IOfficeService officeService,
    ICurrentUserService currentUserService,
    IUserService userService,
    IBirdEmailService birdEmailService,
    IAppointmentVideoCallService videoCallService,
    IAppointmentPaymentService appointmentPaymentService,
    ILogger<AppointmentService> logger,
    IValidator<SeveralAppointmentsRequestCreateDto> createValidatorDto,
    IValidator<RescheduleToSlotRequestDto> rescheduleToSlotValidatorDto,
    IMapper mapper) : IAppointmentService
{
    public async Task<AppointmentResponseDto> AssignAppointmentAsync(AssignAppointmentRequestDto dto)
    {
        var appointmentInfo = await GetByIdAsync(dto.AppointmentId);

        if (appointmentInfo.State.Code != "libre")
        {
            throw new ConflictException("La cita no está disponible para asignar");
        }

        // assignment_patient solo asigna si la cita sigue 'libre'; si otra persona
        // la tomó primero devuelve null y respondemos 409 en lugar de pisar la asignación.
        var appointment = await appointmentRepository.AssignAppointmentAsync(dto.AppointmentId, dto.PatientId, currentUserService.UserId)
            ?? throw new ConflictException("La cita ya fue asignada por otra persona");

        // Send email notification to patient
        var patientInfo = await patientService.GetByIdAsync(dto.PatientId);
        var userInfo = await userService.GetByIdAsync(appointmentInfo.UserId);
        var officeId = userInfo!.Office.Id;
        var officeInfo = await officeService.GetByIdAsync(officeId);

        string? videoCallLink = null;
        if (patientInfo != null)
        {
            // Regla de pago: si la cita tiene precio, se BLOQUEA el video. Generamos el enlace
            // de pago y lo incluimos en el MISMO correo de asignación (sendEmail: false, sin
            // correo aparte); el enlace de la videollamada NO se envía ni se provisiona hasta
            // que el pago se confirme (ver AppointmentPaymentService.OnPaymentApprovedAsync).
            // Si la cita es gratuita (sin precio), se mantiene el flujo anterior: se provisiona
            // el video y su enlace va en el correo de confirmación.
            PaymentLinkResultDto? payment = null;
            var requiresPayment = false;
            try
            {
                var priceUsd = await appointmentPaymentService.GetAppointmentPriceUsdAsync(dto.AppointmentId);
                requiresPayment = priceUsd is > 0;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "No se pudo determinar el precio de la cita {AppointmentId}; se tratará como gratuita",
                    dto.AppointmentId);
            }

            if (requiresPayment)
            {
                try
                {
                    payment = await appointmentPaymentService.GeneratePaymentLinkAsync(dto.AppointmentId, sendEmail: false);
                }
                catch (Exception ex)
                {
                    // Cita de pago pero el enlace falló (p. ej. Wompi caído): se mantiene el
                    // bloqueo del video; el admin puede regenerar el enlace con POST /payment-link.
                    logger.LogWarning(ex,
                        "No se pudo generar el enlace de pago de la cita {AppointmentId}; el correo irá sin botón de pago y el video queda bloqueado hasta pagar",
                        dto.AppointmentId);
                }
            }
            else
            {
                try
                {
                    var provision = await videoCallService.ProvisionForAsync(
                        dto.AppointmentId,
                        $"{patientInfo.Name} {patientInfo.Lastname}");
                    videoCallLink = provision.PatientLink;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "No se pudo provisionar la videollamada para la cita {AppointmentId}; se enviará el correo sin link",
                        dto.AppointmentId);
                }
            }

            await SendConfirmationEmailAsync(patientInfo, officeInfo, appointmentInfo, videoCallLink, payment);
        }

        // Re-fetch para que la respuesta traiga room_name/url/created_at ya persistidas por la provisión
        var fresh = await appointmentRepository.GetByIdAsync(dto.AppointmentId) ?? appointment;
        var response = mapper.Map<AppointmentResponseDto>(fresh);
        response.VideoCallLink = videoCallLink;
        return response;
    }

    public async Task<AppointmentResponseDto> CancelAppointmentAsync(int appointmentId, string? note)
    {
        var info = await GetByIdAsync(appointmentId);

        if (info.State.Code != "asignada")
            throw new ConflictException("Solo se pueden cancelar citas en estado 'asignada'");

        var cancelled = await appointmentRepository.CancelAppointmentAsync(appointmentId, currentUserService.UserId, note)
            ?? throw new ConflictException("La cita ya no se puede cancelar");

        // El turno cancelado no se reutiliza: liberamos la sala de video si existía.
        try
        {
            await videoCallService.DeprovisionAsync(appointmentId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo deprovisionar la videollamada al cancelar la cita {AppointmentId}", appointmentId);
        }

        return mapper.Map<AppointmentResponseDto>(cancelled);
    }

    public async Task<AppointmentResponseDto> MarkNoShowAsync(int appointmentId, string? note)
    {
        var info = await GetByIdAsync(appointmentId);

        if (info.State.Code != "en_atencion")
            throw new ConflictException("Solo se puede marcar 'no asistió' en citas en atención");

        var result = await appointmentRepository.MarkNoShowAsync(appointmentId, currentUserService.UserId, note)
            ?? throw new ConflictException("La cita no está en atención");

        try
        {
            await videoCallService.DeprovisionAsync(appointmentId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo deprovisionar la videollamada al marcar 'no asistió' la cita {AppointmentId}", appointmentId);
        }

        return mapper.Map<AppointmentResponseDto>(result);
    }

    // Combina fecha (yyyy-MM-dd) y hora de inicio (HH:mm:ss) en un instante comparable.
    private static DateTime StartOf(AppointmentResponseDto a) =>
        DateTime.ParseExact($"{a.DateAppointment} {a.StartHour}", "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public async Task ProcessAutomaticTransitionsAsync()
    {
        var changed = await appointmentRepository.ProcessTransitionsAsync();

        foreach (var (appointmentId, toState) in changed)
        {
            // Al finalizar liberamos la sala de video para no consumir cupo mensual.
            if (toState == "finalizada")
            {
                try
                {
                    await videoCallService.DeprovisionAsync(appointmentId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "No se pudo deprovisionar la videollamada al finalizar la cita {AppointmentId}", appointmentId);
                }
            }
        }
    }

    public async Task ProcessUnpaidCancellationsAsync(int minutesBefore)
    {
        var ids = await appointmentRepository.CancelUnpaidAppointmentsAsync(minutesBefore);

        foreach (var id in ids)
        {
            try
            {
                // Si por alguna razón había sala de video provisionada, la liberamos
                // (en el flujo con pago el video no se provisiona hasta pagar, así que
                // normalmente no habrá nada que liberar).
                try
                {
                    await videoCallService.DeprovisionAsync(id);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "No se pudo deprovisionar la videollamada de la cita {AppointmentId} cancelada por impago", id);
                }

                var appointment = await GetByIdAsync(id);
                if (appointment.Patient is null)
                    continue;

                var patientInfo = await patientService.GetByIdAsync(appointment.Patient.Id);
                if (patientInfo is null || string.IsNullOrWhiteSpace(patientInfo.Email))
                    continue;

                var userInfo = await userService.GetByIdAsync(appointment.UserId);
                if (userInfo is null)
                    continue;

                var officeInfo = await officeService.GetByIdAsync(userInfo.Office.Id);

                await SendCancellationEmailAsync(patientInfo, officeInfo, appointment);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "No se pudo notificar la cancelación por impago de la cita {AppointmentId}", id);
            }
        }
    }

    public async Task ProcessRemindersAsync(int hoursAhead)
    {
        var ids = await appointmentRepository.GetAppointmentsForRemindersAsync(hoursAhead);

        foreach (var id in ids)
        {
            try
            {
                var appointment = await GetByIdAsync(id);
                if (appointment.Patient is null)
                    continue;

                var patientInfo = await patientService.GetByIdAsync(appointment.Patient.Id);
                if (patientInfo is null)
                    continue;

                var userInfo = await userService.GetByIdAsync(appointment.UserId);
                if (userInfo is null)
                    continue;

                var officeInfo = await officeService.GetByIdAsync(userInfo.Office.Id);

                var patientLink = await videoCallService.GetPatientLinkAsync(
                    id, $"{patientInfo.Name} {patientInfo.Lastname}");

                await SendReminderEmailAsync(patientInfo, officeInfo, appointment, patientLink);
                await appointmentRepository.MarkReminderAsSentAsync(id, hoursAhead);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "No se pudo enviar el recordatorio ({Hours}h) de la cita {AppointmentId}", hoursAhead, id);
            }
        }
    }

    public async Task<int> CreateSeveralAppointmentsAsync(SeveralAppointmentsRequestCreateDto dto)
    {
        var loggedUserId = currentUserService.UserId!;

        if (loggedUserId == null)
            throw new UnauthorizedException("No te encuentras autenticado");
        
        var validationResult = await createValidatorDto.ValidateAsync(dto);
        if (!validationResult.IsValid)
        {
            var errors = string.Join(" | ", validationResult.Errors.Select(e => e.ErrorMessage));
            throw new BadRequestException(errors);
        }

        var diary = await appointmentRepository.CreateSeveralAppointmentsAsync(dto.Dates.ToArray(), dto.StartHour, dto.EndHour, dto.DurationId, dto.DoctorId, dto.SpecialityId, loggedUserId);

        // create_diary devuelve -1 cuando detecta un solape al momento de insertar
        // (otra agenda se creó entre la validación y el INSERT). La verificación
        // atómica dentro de la función es la garantía real de no-solape.
        if (diary == -1)
            throw new ConflictException("El médico ya tiene una agenda programada en el horario y fechas seleccionadas.");

        return mapper.Map<int>(diary);
    }

    public async Task<AppointmentResponseDto> RescheduleToSlotAsync(RescheduleToSlotRequestDto dto)
    {
        var validationResult = await rescheduleToSlotValidatorDto.ValidateAsync(dto);
        if (!validationResult.IsValid)
        {
            var errors = string.Join(" | ", validationResult.Errors.Select(e => e.ErrorMessage));
            throw new BadRequestException(errors);
        }

        var oldAppointment = await GetByIdAsync(dto.OldAppointmentId);
        var newAppointment = await GetByIdAsync(dto.NewAppointmentId);

        if (oldAppointment.State.Code != "asignada")
            throw new ConflictException("Solo se pueden reagendar citas en estado 'asignada'");

        if (newAppointment.State.Code != "libre")
            throw new ConflictException("El turno destino no está disponible");

        if (newAppointment.Speciality.Id != oldAppointment.Speciality.Id)
            throw new BadRequestException("El turno destino debe ser de la misma especialidad");

        if (StartOf(newAppointment) <= StartOf(oldAppointment))
            throw new BadRequestException("El turno destino debe ser posterior a la cita original");

        // La operación es atómica en DB; si el destino fue tomado en el intermedio
        // devuelve null y respondemos 409 en vez de pisar la asignación.
        var reschedule = await appointmentRepository.RescheduleToSlotAsync(
                dto.OldAppointmentId, dto.NewAppointmentId, currentUserService.UserId, dto.Note)
            ?? throw new ConflictException("El turno destino ya no está disponible");

        // Al liberar el slot viejo, borramos su room en Daily y limpiamos las columnas en DB.
        // El nuevo slot NO se auto-provisiona (evita consumir cupo mensual sin decisión explícita);
        // el admin debe llamar POST /appointments/{id}/video/provision si quiere videollamada.
        try
        {
            await videoCallService.DeprovisionAsync(dto.OldAppointmentId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "No se pudo deprovisionar la videollamada de la cita {OldId} durante el reagendamiento",
                dto.OldAppointmentId);
        }

        return mapper.Map<AppointmentResponseDto>(reschedule);
    }

    public async Task<IEnumerable<AppointmentResponseDto>> GetAllAsync(string dateSelected, int? specialityId, int? doctorId, bool? isOccuped, int? limit, int? offset, string? state)
    {
        var appointments = await appointmentRepository.GetAllAsync(dateSelected, specialityId, doctorId, isOccuped, limit, offset, state);
        return mapper.Map<IEnumerable<AppointmentResponseDto>>(appointments);
    }

    public async Task<AppointmentResponseDto> GetByIdAsync(int id)
    {
        var appointment = await appointmentRepository.GetByIdAsync(id);
        return mapper.Map<AppointmentResponseDto>(appointment) ?? throw new NotFoundException("Cita no encontrada");
    }

    public async Task<IEnumerable<AppointmentHistoryResponseDto>> GetHistoryAsync(int appointmentId)
    {
        // 404 si la cita no existe.
        _ = await GetByIdAsync(appointmentId);

        var rows = await appointmentRepository.GetHistoryAsync(appointmentId);

        return rows.Select(h => new AppointmentHistoryResponseDto
        {
            Id = h.Id,
            FromState = h.FromStateId.HasValue
                ? new AppointmentStateDto
                {
                    Id = h.FromStateId.Value,
                    Code = h.FromStateCode ?? string.Empty,
                    Name = h.FromStateName ?? string.Empty,
                    Color = h.FromStateColor ?? string.Empty
                }
                : null,
            ToState = new AppointmentStateDto
            {
                Id = h.ToStateId,
                Code = h.ToStateCode,
                Name = h.ToStateName,
                Color = h.ToStateColor
            },
            Reason = h.Reason,
            Note = h.Note,
            ChangedBy = h.ChangedById.HasValue
                ? new UserMinimalDto
                {
                    Id = h.ChangedById.Value,
                    Name = h.ChangedByName ?? string.Empty,
                    Lastname = h.ChangedByLastname ?? string.Empty,
                    Role = h.ChangedByRole ?? string.Empty
                }
                : null,
            CreatedAt = h.CreatedAt
        }).ToList();
    }

    public async Task<IEnumerable<AppointmentResponseDto>> GetByPatientNeedAppointmentAsync(int specialityId, string startHour, string dateSelected)
    {
        var appointments = await appointmentRepository.GetByPatientNeedAppointmentAsync(specialityId, startHour, dateSelected);
        return mapper.Map<IEnumerable<AppointmentResponseDto>>(appointments);
    }

    public async Task<IEnumerable<OccupationAppointmentsPerMonthResponseDto>> GetOccupationAppointmentsPerMonthAsync(int year, int month, int? doctorId)
    {
        var days = await appointmentRepository.GetOccupationAppointmentsPerMonthAsync(year, month, doctorId);
        return mapper.Map<IEnumerable<OccupationAppointmentsPerMonthResponseDto>>(days);
    }

    public async Task<IEnumerable<AppointmentResponseDto>> GetRecommendationsForPatientAsync(int specialityId, string dateSelected)
    {
        var appointments = await appointmentRepository.GetRecommendationsForPatientAsync(specialityId, dateSelected);
        return mapper.Map<IEnumerable<AppointmentResponseDto>>(appointments);
    }

    public async Task SendConfirmationEmailAsync(PatientResponseDto patientResponseDto, OfficeResponseDto officeResponseDto, AppointmentResponseDto appointmentResponseDto, string? videoCallLink = null, PaymentLinkResultDto? payment = null)
    {
        var templateDto = new AppointmentConfirmationEmailDto
        {
            ToName = $"{patientResponseDto.Name} {patientResponseDto.Lastname}",
            OfficeName = officeResponseDto.Name,
            OfficeNit = officeResponseDto.Nit,
            OfficeAddress = officeResponseDto.Address,
            OfficeBrandUrl = officeResponseDto.Brand,
            DoctorName = $"Dr. {appointmentResponseDto.Doctor.Name} {appointmentResponseDto.Doctor.LastName}".Trim(),
            SpecialityName = appointmentResponseDto.Speciality.Name,
            DateAppointment = appointmentResponseDto.DateAppointment,
            StartHour = appointmentResponseDto.StartHour,
            EndHour = appointmentResponseDto.EndHour,
            VideoCallLink = videoCallLink,
            CheckoutUrl = payment?.CheckoutUrl,
            AmountUsd = payment is null ? null : payment.AmountUsd.ToString("N2", CultureInfo.InvariantCulture),
            AmountCop = payment is null ? null : payment.AmountCop.ToString("N0", CultureInfo.InvariantCulture)
        };

        var htmlContent = AppointmentEmailTemplateHelper
            .BuildConfirmationEmail(templateDto);

        await birdEmailService.SendEmailAssignationAsync(
            patientResponseDto.Email.Trim(),
            templateDto.ToName,
            "Confirmación de cita médica",
            htmlContent
        );
    }
    
    public async Task SendReminderEmailAsync(PatientResponseDto patientResponseDto, OfficeResponseDto officeResponseDto, AppointmentResponseDto appointmentResponseDto, string? videoCallLink = null)
    {
        var templateDto = new AppointmentReminderEmailDto
        {
            ToName = $"{patientResponseDto.Name} {patientResponseDto.Lastname}",
            OfficeName = officeResponseDto.Name,
            OfficeNit = officeResponseDto.Nit,
            OfficeAddress = officeResponseDto.Address,
            OfficeBrandUrl = officeResponseDto.Brand,
            DoctorName = $"Dr. {appointmentResponseDto.Doctor.Name} {appointmentResponseDto.Doctor.LastName}".Trim(),
            SpecialityName = appointmentResponseDto.Speciality.Name,
            DateAppointment = appointmentResponseDto.DateAppointment,
            StartHour = appointmentResponseDto.StartHour,
            EndHour = appointmentResponseDto.EndHour,
            VideoCallLink = videoCallLink
        };

        var htmlContent = AppointmentEmailTemplateHelper
            .BuildReminderEmail(templateDto);

        await birdEmailService.SendEmailReminderAsync(
            patientResponseDto.Email.Trim(),
            templateDto.ToName,
            "Recordatorio de cita médica",
            htmlContent
        );
    }

    public async Task SendCancellationEmailAsync(PatientResponseDto patientResponseDto, OfficeResponseDto officeResponseDto, AppointmentResponseDto appointmentResponseDto)
    {
        var templateDto = new AppointmentCancellationEmailDto
        {
            ToName = $"{patientResponseDto.Name} {patientResponseDto.Lastname}",
            OfficeName = officeResponseDto.Name,
            OfficeAddress = officeResponseDto.Address,
            DoctorName = $"Dr. {appointmentResponseDto.Doctor.Name} {appointmentResponseDto.Doctor.LastName}".Trim(),
            SpecialityName = appointmentResponseDto.Speciality.Name,
            DateAppointment = appointmentResponseDto.DateAppointment,
            StartHour = appointmentResponseDto.StartHour,
            EndHour = appointmentResponseDto.EndHour
        };

        var htmlContent = AppointmentEmailTemplateHelper.BuildCancellationEmail(templateDto);

        await birdEmailService.SendEmailAssignationAsync(
            patientResponseDto.Email.Trim(),
            templateDto.ToName,
            "Tu cita fue cancelada por falta de pago",
            htmlContent
        );
    }

    public async Task<IEnumerable<AppointmentResponseDto>> GetAllByUserAsync(string dateSelected, int? specialityId, int? limit, int? offset, string? state)
    {
        var loggedUserId = currentUserService.UserId
            ?? throw new UnauthorizedException("No te encuentras autenticado");

        // Si se filtra por estado, ese filtro manda y no forzamos "solo ocupadas"
        // (así ?state=libre también funciona). Sin estado, se mantiene la regla
        // de negocio por defecto: únicamente las citas ocupadas.
        bool? isOccuped = state is null ? true : null;

        var appointments = await appointmentRepository.GetAllByUserAsync(dateSelected, loggedUserId, specialityId, isOccuped, limit, offset, state);
        return mapper.Map<IEnumerable<AppointmentResponseDto>>(appointments);
    }

    public async Task<IEnumerable<AppointmentResponseDto>> GetAllByPatientAsync(int patientId, int? specialityId, string? startDate, int? limit, int? offset)
    {
        var appointments = await appointmentRepository.GetAllByPatientAsync(patientId, specialityId, startDate, limit, offset);
        return mapper.Map<IEnumerable<AppointmentResponseDto>>(appointments);
    }

    public async Task<AppointmentVideoProvisionResultDto> ProvisionVideoCallAsync(int appointmentId)
    {
        var appointment = await GetByIdAsync(appointmentId);

        if (appointment.Patient is null)
            throw new BadRequestException("La cita no tiene paciente asignado");

        var patientDisplayName = $"{appointment.Patient.Name} {appointment.Patient.Lastname}";
        var result = await videoCallService.ProvisionForAsync(appointmentId, patientDisplayName);

        var patientInfo = await patientService.GetByIdAsync(appointment.Patient.Id);
        if (patientInfo != null)
        {
            var userInfo = await userService.GetByIdAsync(appointment.UserId);
            var officeInfo = await officeService.GetByIdAsync(userInfo!.Office.Id);
            await SendConfirmationEmailAsync(patientInfo, officeInfo, appointment, result.PatientLink);
        }

        return result;
    }

    public async Task<DoctorMeetingTokenResultDto> IssueDoctorMeetingTokenAsync(int appointmentId)
    {
        var appointment = await GetByIdAsync(appointmentId);
        var doctorDisplayName = $"Dr. {appointment.Doctor.Name} {appointment.Doctor.LastName}".Trim();
        return await videoCallService.IssueDoctorTokenAsync(appointmentId, doctorDisplayName);
    }

    public async Task DeprovisionVideoCallAsync(int appointmentId)
    {
        _ = await GetByIdAsync(appointmentId);
        await videoCallService.DeprovisionAsync(appointmentId);
    }
}
