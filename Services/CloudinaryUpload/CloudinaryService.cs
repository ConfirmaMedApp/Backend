using Backend.Entities.CloudinaryUpload;
using Backend.Exceptions.BadRequest;
using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Microsoft.Extensions.Options;

namespace Backend.Services.CloudinaryUpload;

public class CloudinaryService(IOptions<CloudinarySettings> config, ILogger<CloudinaryService> logger) : ICloudinaryService
{
    private readonly Cloudinary cloudinary = new(new Account(
        config.Value.CloudName,
        config.Value.ApiKey,
        config.Value.ApiSecret
    ))
    {
        Api = { Secure = true }
    };

    public Task<bool> DeleteFileAsync(string publicId)
    {
        throw new NotImplementedException();
    }

    public async Task<string> UploadImageAsync(IFormFile file, string? folder = null)
    {
        if (file.Length == 0)
            throw new ArgumentException("El archivo está vacío");

        var allowedTypes = new[] { "image/jpeg", "image/jpg", "image/png", "image/gif", "image/webp" };
        if (!allowedTypes.Contains(file.ContentType.ToLower()))
            throw new ArgumentException("El archivo debe ser una imagen (JPEG, PNG, GIF o WebP)");

        try
        {
            using var stream = file.OpenReadStream();
            
            var uploadParams = new ImageUploadParams
            {
                File = new FileDescription(file.FileName, stream),
                Folder = string.IsNullOrWhiteSpace(folder) ? "/" : folder,
                UseFilename = true,
                UniqueFilename = true,
                Overwrite = false
            };

            var uploadResult = await cloudinary.UploadAsync(uploadParams);

            if (uploadResult.Error != null)
            {
                logger.LogError("Error al subir imagen a Cloudinary: {Error}", uploadResult.Error.Message);
                throw new BadRequestException($"Error al subir la imagen: {uploadResult.Error.Message}");
            }

            return uploadResult.SecureUrl.ToString();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error inesperado al subir imagen");
            throw;
        }
    }

    public async Task<string> UploadDocumentAsync(IFormFile file, string? folder = null)
    {
        if (file.Length == 0)
            throw new ArgumentException("El archivo está vacío");

        var allowedTypes = new[]
        {
            "application/pdf",
            "application/msword",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "application/vnd.ms-excel",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "text/plain"
        };
        if (!allowedTypes.Contains(file.ContentType.ToLower()))
            throw new ArgumentException("El archivo debe ser un documento (PDF, Word, Excel o texto)");

        try
        {
            using var stream = file.OpenReadStream();

            var uploadParams = new RawUploadParams
            {
                File = new FileDescription(file.FileName, stream),
                Folder = string.IsNullOrWhiteSpace(folder) ? "/" : folder,
                UseFilename = true,
                UniqueFilename = true,
                Overwrite = false
            };

            var uploadResult = await cloudinary.UploadAsync(uploadParams);

            if (uploadResult.Error != null)
            {
                logger.LogError("Error al subir documento a Cloudinary: {Error}", uploadResult.Error.Message);
                throw new BadRequestException($"Error al subir el documento: {uploadResult.Error.Message}");
            }

            return uploadResult.SecureUrl.ToString();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error inesperado al subir documento");
            throw;
        }
    }

    private static readonly string[] AnnexImageTypes =
        { "image/jpeg", "image/jpg", "image/png", "image/gif", "image/webp" };

    private static readonly string[] AnnexDocumentTypes =
    {
        "application/pdf",
        "application/msword",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.ms-excel",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "text/plain"
    };

    public async Task<string> UploadAnnexAsync(IFormFile file, string? folder = null)
    {
        if (file.Length == 0)
            throw new ArgumentException("El archivo está vacío");

        var contentType = file.ContentType.ToLower();
        var isImage = AnnexImageTypes.Contains(contentType);
        var isDocument = AnnexDocumentTypes.Contains(contentType);

        if (!isImage && !isDocument)
            throw new ArgumentException(
                "El archivo debe ser una imagen (JPEG, PNG, GIF o WebP) o un documento (PDF, Word, Excel o texto)");

        try
        {
            using var stream = file.OpenReadStream();
            var fileDescription = new FileDescription(file.FileName, stream);
            var folderPath = string.IsNullOrWhiteSpace(folder) ? "/" : folder;

            // El overload de UploadAsync se resuelve por el tipo estático de los params,
            // así que hay que pasar el tipo concreto: las imágenes van como recurso 'image'
            // (habilita vistas/transformaciones) y los documentos como 'raw'.
            UploadResult uploadResult = isImage
                ? await cloudinary.UploadAsync(new ImageUploadParams
                {
                    File = fileDescription,
                    Folder = folderPath,
                    UseFilename = true,
                    UniqueFilename = true,
                    Overwrite = false
                })
                : await cloudinary.UploadAsync(new RawUploadParams
                {
                    File = fileDescription,
                    Folder = folderPath,
                    UseFilename = true,
                    UniqueFilename = true,
                    Overwrite = false
                });

            if (uploadResult.Error != null)
            {
                logger.LogError("Error al subir anexo a Cloudinary: {Error}", uploadResult.Error.Message);
                throw new BadRequestException($"Error al subir el archivo: {uploadResult.Error.Message}");
            }

            return uploadResult.SecureUrl.ToString();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error inesperado al subir anexo");
            throw;
        }
    }

    public Task<string> UploadVideoAsync(IFormFile file, string? folder = null)
    {
        throw new NotImplementedException();
    }
}
