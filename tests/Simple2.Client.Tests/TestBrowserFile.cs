using System.Text;
using Microsoft.AspNetCore.Components.Forms;

namespace Simple2.Client.Tests;

internal sealed class TestBrowserFile(string name, string text, long? reportedSize = null) : IBrowserFile
{
    public string Name => name;
    public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
    public long Size => reportedSize ?? Encoding.UTF8.GetByteCount(text);
    public string ContentType => "text/plain";
    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
    {
        if (Size > maxAllowedSize) throw new IOException("Too large.");
        return new MemoryStream(Encoding.UTF8.GetBytes(text));
    }
}
