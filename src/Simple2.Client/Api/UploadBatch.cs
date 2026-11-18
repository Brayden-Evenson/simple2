using Microsoft.AspNetCore.Components.Forms;
using Simple2.Contracts;

namespace Simple2.Client.Api;

public sealed class UploadBatch
{
    public const int MaximumFiles = 20;
    private readonly List<UploadSelection> items = [];
    public IReadOnlyList<UploadSelection> Items => items;
    public bool Running { get; private set; }
    public string? Progress { get; private set; }
    public ApiException? Error { get; private set; }
    public bool CanRun => !Running && Error?.IsCoolingDown != true && items.Any(x => !x.Uploaded && !x.Invalid);
    public event Action? Changed;

    public void RejectTooMany()
    {
        if (Running) return;
        items.Clear();
        Error = ApiException.Validation("file", $"Choose at most {MaximumFiles} files at a time.");
    }

    public void Select(IReadOnlyList<IBrowserFile> files)
    {
        if (Running) return;
        if (files.Count > MaximumFiles) { RejectTooMany(); return; }
        items.Clear();
        Error = null;
        foreach (var file in files)
        {
            var error = file.Size is <= 0 or > PublicLimits.MaximumFileBytes
                ? "Choose a nonempty file up to 10,000,000 bytes."
                : !PublicLimits.SupportedFileExtensions.Contains(Path.GetExtension(file.Name), StringComparer.OrdinalIgnoreCase)
                    ? "Supported files are TXT, MD, DOC, DOCX, and text-based PDF." : null;
            items.Add(new(file) { Invalid = error is not null, Error = error is null ? null : ApiException.Validation("file", error) });
        }
    }

    public async Task<int> RunAsync(Func<IBrowserFile, CancellationToken, Task<DocumentDto>> upload, CancellationToken ct)
    {
        if (!CanRun) return 0;
        Running = true;
        Error = null;
        var succeeded = 0;
        var remaining = items.Where(x => !x.Uploaded && !x.Invalid).ToArray();
        try
        {
            for (var index = 0; index < remaining.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var item = remaining[index];
                Progress = $"Indexing {index + 1} of {remaining.Length}: {item.File.Name}";
                item.Error = null;
                Changed?.Invoke();
                try
                {
                    await upload(item.File, ct);
                    ct.ThrowIfCancellationRequested();
                    item.Uploaded = true;
                    succeeded++;
                }
                catch (ApiException error)
                {
                    item.Error = error;
                    if (error.IsAccessFailure) throw;
                    if (error.StatusCode == 429) { Error = error; break; }
                }
                Changed?.Invoke();
            }
            return succeeded;
        }
        finally { Running = false; Progress = null; Changed?.Invoke(); }
    }
}

public sealed class UploadSelection(IBrowserFile file)
{
    public IBrowserFile File { get; } = file;
    public bool Uploaded { get; set; }
    public bool Invalid { get; init; }
    public ApiException? Error { get; set; }
}
