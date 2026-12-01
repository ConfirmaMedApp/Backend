namespace Backend.Services.CloudinaryUpload;

public interface ICloudinaryService
{
    Task<string> UploadImageAsync(IFormFile file, string? folder = null);
    Task<string> UploadDocumentAsync(IFormFile file, string? folder = null);
    // Anexo de una cita: acepta tanto documentos (PDF/Word/Excel/texto) como imágenes
    // (JPEG/PNG/GIF/WebP) y elige el tipo de subida de Cloudinary según el Content-Type.
    Task<string> UploadAnnexAsync(IFormFile file, string? folder = null);
    Task<string> UploadVideoAsync(IFormFile file, string? folder = null);
    Task<bool> DeleteFileAsync(string publicId);
}
