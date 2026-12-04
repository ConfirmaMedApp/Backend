using Backend.DTOs.Appointments.Responses;

namespace Backend.Repositories.Appointments;

public interface IAppointmentRepository
{
    Task<int> CreateSeveralAppointmentsAsync(string[] dates,
        string startHour,
        string endHour,
        int durationId,
        int doctorId,
        int specialityId,
        int? userId);
    
    Task<bool> VerifyDuplicateAppointmentsAsync(string[] dates,
        string startHour,
        string endHour,
        int doctorId);

    // Precio (USD) configurado para el combo doctor+especialidad.
    // Devuelve null si no existe la relación o no tiene precio asignado.
    Task<decimal?> GetDoctorSpecialityPriceUsdAsync(int doctorId, int specialityId);
    
    Task<AppointmentFlatDto?> RescheduleToSlotAsync(int oldAppointmentId, int newAppointmentId, int? userId, string? note);
    Task<IEnumerable<(DateOnly CalendarDate, string StatusDay, string Color)>> GetOccupationAppointmentsPerMonthAsync(int year, int month, int? doctorId);
    Task<IEnumerable<AppointmentFlatDto>> GetAllAsync(string dateSelected, int? specialityId, int? doctorId, bool? isOccuped, int? limit, int? offset, string? state);
    Task<IEnumerable<AppointmentFlatDto>> GetAllByUserAsync(string dateSelected, int userId, int? specialityId, bool? isOccuped, int? limit, int? offset, string? state);
    Task<AppointmentFlatDto?> GetByIdAsync(int id);
    Task<IEnumerable<AppointmentHistoryFlatDto>> GetHistoryAsync(int appointmentId);
    Task<AppointmentFlatDto?> AssignAppointmentAsync(int appointmentId, int patientId, int? userId);
    Task<AppointmentFlatDto?> CancelAppointmentAsync(int appointmentId, int? userId, string? note);
    Task<AppointmentFlatDto?> MarkNoShowAsync(int appointmentId, int? userId, string? note);
    Task<IEnumerable<AppointmentFlatDto>> GetByPatientNeedAppointmentAsync(int specialityId, string startHour, string dateSelected);
    Task<IEnumerable<AppointmentFlatDto>> GetRecommendationsForPatientAsync(int specialityId, string dateSelected);
    
    Task<IEnumerable<(int AppointmentId, string ToState)>> ProcessTransitionsAsync();

    // Cancela (estado del sistema, motivo 'impago') las citas 'asignada' sin pagar
    // a las que les faltan `minutesBefore` minutos o menos para iniciar.
    // Devuelve los ids de las citas canceladas.
    Task<IEnumerable<int>> CancelUnpaidAppointmentsAsync(int minutesBefore);

    Task<IEnumerable<int>> GetAppointmentsForRemindersAsync(int hoursAhead);
    Task MarkReminderAsSentAsync(int appointmentId, int hourWindow);
    
    Task<bool> IsSlotAvailableAsync(int newAppointmentId);
    Task<bool> HasPatientAssignedAsync(int oldAppointmentId);

    Task<IEnumerable<AppointmentFlatDto>> GetAllByPatientAsync(int patientId, int? specialityId, string? startDate, int? limit, int? offset);

    Task UpdateVideoRoomAsync(int appointmentId, string roomName, string roomUrl);
    Task ClearVideoRoomAsync(int appointmentId);

    Task<AppointmentVideoContextDto?> GetVideoContextAsync(int appointmentId);
}
