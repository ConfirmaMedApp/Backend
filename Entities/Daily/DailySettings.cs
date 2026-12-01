namespace Backend.Entities.Daily;

public class DailySettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.daily.co/v1/";
    public string SubDomain { get; set; } = string.Empty;
    public int MaxCallDurationMinutes { get; set; } = 45;
    public int MonthlyRoomsLimit { get; set; } = 30;
    public int ExpirationGraceMinutes { get; set; } = 5;

    // Origen del frontend donde vive la página pública de teleconsulta del paciente
    // (p. ej. https://app.confirmamed.co). El link que se manda por correo apunta a
    // {PatientAppBaseUrl}/teleconsulta/{appointmentId} y esa página embebe la llamada
    // de Daily en un iframe y permite subir anexos. Si queda vacío, se envía el enlace
    // crudo de Daily (comportamiento anterior), para no romper nada si no está configurado.
    public string PatientAppBaseUrl { get; set; } = string.Empty;
}
