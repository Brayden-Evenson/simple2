using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Simple2.Contracts;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Documents;

internal sealed record UploadedDocument(byte[] Bytes, string Filename, string? Name);

internal static class MultipartUpload
{
    // Called only inside the authorized endpoint, after the global CSRF middleware.
    public static async Task<UploadedDocument> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw ApiFault.Validation("file", "Use multipart/form-data with a file field.");
        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 128) throw ApiFault.Validation("file", "Invalid multipart boundary.");
        var reader = new MultipartReader(boundary, request.Body)
        {
            HeadersCountLimit = 8,
            HeadersLengthLimit = 4096,
            BodyLengthLimit = PublicLimits.MaximumFileBytes
        };
        byte[]? file = null;
        string? filename = null;
        string? name = null;
        var sections = 0;
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ct)) is not null)
        {
            if (++sections > 2 || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || disposition.DispositionType != "form-data")
                throw ApiFault.Validation("file", "Upload one file and an optional name.");
            var field = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
            if (field == "file" && file is null)
            {
                filename = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
                if (string.IsNullOrWhiteSpace(filename) || filename.Length > 1024) throw ApiFault.Validation("file", "A filename is required.");
                file = await ReadBoundedAsync(section.Body, PublicLimits.MaximumFileBytes, ct);
            }
            else if (field == "name" && name is null)
                name = new UTF8Encoding(false, true).GetString(await ReadBoundedAsync(section.Body, 512, ct));
            else throw ApiFault.Validation("file", "Upload one file and an optional name.");
        }
        if (file is null || filename is null) throw ApiFault.Validation("file", "A file field is required.");
        return new(file, filename, name);
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream input, long maximum, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16_384];
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + count > maximum) throw ApiFault.Validation("file", "The upload exceeds the size limit.");
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        return output.ToArray();
    }
}
