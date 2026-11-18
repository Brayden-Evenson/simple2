using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Xml;
using Simple2.Contracts;
using Simple2.Server.Configuration;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Documents;

public sealed class DocumentExtraction(ServerSettings settings)
{
    public async Task<string> ExtractAsync(byte[] bytes, string filename, CancellationToken ct)
    {
        if (bytes.LongLength == 0 || bytes.LongLength > PublicLimits.MaximumFileBytes)
            throw ApiFault.Validation("file", $"Choose a nonempty file no larger than {PublicLimits.MaximumFileBytes:N0} bytes.");
        var extension = Path.GetExtension(filename).ToLowerInvariant();
        if (!PublicLimits.SupportedFileExtensions.Contains(extension))
            throw new ApiFault(400, "unsupported_document", "Supported files are TXT, MD, DOC, DOCX, and text-based PDF.");
        try
        {
            var text = extension switch
            {
                ".txt" or ".md" => await ReadTextAsync(bytes, ct),
                ".docx" => ReadDocx(bytes, ct),
                // Binary parsers run synchronously in a short-lived, bounded worker. No jobs or retained originals.
                ".doc" or ".pdf" => await ReadBinaryInWorkerAsync(bytes, extension, ct),
                _ => throw InvalidDocument()
            };
            return ValidateText(text);
        }
        catch (ApiFault) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is InvalidDataException or IOException or XmlException or ArgumentException or NotSupportedException)
        { throw InvalidDocument(); }
    }

    internal static string ValidateText(string? text)
    {
        if (text is null || text.Length > PublicLimits.MaximumDocumentCharacters)
            throw ApiFault.Validation("content", $"Extracted text must not exceed {PublicLimits.MaximumDocumentCharacters:N0} characters.");
        text = text.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t' or '\f')))
            throw InvalidDocument();
        return text;
    }

    internal static string DisplayName(string? name, bool fromFilename = false)
    {
        if (name is null) throw ApiFault.Validation("name", "Enter a document name.");
        if (fromFilename) name = name.Replace('\\', '/').Split('/')[^1];
        var sanitized = new string(name.Select(c => char.IsControl(c) || c is '/' or '\\' or '<' or '>' or ':' or '"' or '|' or '?' or '*' ? '_' : c).ToArray()).Trim();
        if (fromFilename) sanitized = TextBounds.Clip(sanitized, PublicLimits.MaximumDocumentNameLength);
        if (sanitized.Length is < 1 or > PublicLimits.MaximumDocumentNameLength || sanitized is "." or "..")
            throw ApiFault.Validation("name", $"Use a name from 1 to {PublicLimits.MaximumDocumentNameLength} characters.");
        return sanitized;
    }

    private static async Task<string> ReadTextAsync(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, false);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            if (text.Length + read > PublicLimits.MaximumDocumentCharacters) throw ApiFault.Validation("file", "The extracted document is too long.");
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    internal static string ReadDocx(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        if (zip.Entries.Count > 2048) throw InvalidDocument();
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            expanded = checked(expanded + entry.Length);
            if (expanded > 32_000_000 || entry.Length > 8_000_000) throw InvalidDocument();
        }
        if (zip.Entries.Count(x => x.FullName == "word/document.xml") != 1) throw InvalidDocument();
        using var input = zip.GetEntry("word/document.xml")!.Open();
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 4_000_000,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true
        });
        var text = new StringBuilder();
        var inText = false;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NamespaceURI == "http://schemas.openxmlformats.org/wordprocessingml/2006/main")
            {
                if (reader.LocalName == "t") inText = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p") text.AppendLine();
                else if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "tab" or "br") text.Append(' ');
            }
            if (inText && reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
                text.Append(reader.Value);
            if (text.Length > PublicLimits.MaximumDocumentCharacters) throw ApiFault.Validation("file", "The extracted document is too long.");
        }
        return text.ToString();
    }

    private async Task<string> ReadBinaryInWorkerAsync(byte[] bytes, string extension, CancellationToken ct)
    {
        var directory = Path.Combine(settings.TempDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var input = Path.Combine(directory, "input" + extension);
        var output = Path.Combine(directory, "output.txt");
        try
        {
            await File.WriteAllBytesAsync(input, bytes, ct);
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                WorkingDirectory = directory
            };
            start.ArgumentList.Add(typeof(DocumentExtraction).Assembly.Location);
            start.ArgumentList.Add("--extract-file");
            start.ArgumentList.Add(input);
            start.ArgumentList.Add(output);
            // Do not pass server credentials to the extraction subprocess.
            start.Environment.Clear();
            foreach (var key in new[] { "PATH", "SystemRoot", "DOTNET_ROOT", "TEMP", "TMP", "HOME", "USERPROFILE" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            start.Environment["DOTNET_GCHeapHardLimit"] = "0x10000000";
            using var process = Process.Start(start) ?? throw InvalidDocument();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                while (!process.HasExited)
                {
                    await Task.Delay(50, timeout.Token);
                    process.Refresh();
                    if (!process.HasExited && process.WorkingSet64 > 384_000_000) throw InvalidDocument();
                }
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length > PublicLimits.MaximumDocumentCharacters * 4L)
                    throw InvalidDocument();
                return await File.ReadAllTextAsync(output, Encoding.UTF8, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw InvalidDocument(); }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); }
            }
        }
        finally
        {
            await DeleteTemporaryDirectoryAsync(directory);
        }
    }

    private static async Task DeleteTemporaryDirectoryAsync(string directory)
    {
        // Windows/AV can briefly retain a terminated parser's file/CWD handles. Finish cleanup
        // even after cancellation and retry boundedly rather than returning with an original left behind.
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 5)
                    throw new ApiFault(500, "internal_error", "Private temporary-file cleanup failed. Contact the administrator.");
                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), CancellationToken.None);
            }
        }
    }

    internal static ApiFault InvalidDocument() => new(400, "invalid_document", "The document is corrupt, encrypted, empty, image-only, or exceeds safe extraction limits. Use a supported text-based document.");
}
