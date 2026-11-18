using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Auth;
using Simple2.Server.Configuration;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;
using Simple2.Server.Rag;

namespace Simple2.Server.Documents;

public static class DocumentEndpoints
{
    public static void MapDocuments(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/admin/documents").RequireAuthorization("AdminAccess");
        group.MapGet("/upload-options", (ServerSettings settings) =>
            Results.Ok(new DocumentUploadOptionsDto(settings.DocumentUploadFileLimit)));
        group.MapGet("", async (int? offset, int? limit, AppDbContext db, CancellationToken ct) =>
        {
            var (start, count) = Pagination.Validate(offset, limit);
            var total = await db.Documents.CountAsync(ct);
            var documents = await db.Documents.AsNoTracking().OrderByDescending(x => x.AddedAt).ThenBy(x => x.Id)
                .Skip(start).Take(count).Select(x => new DocumentDto(x.Id, x.Name, x.AddedAt, x.Characters, x.Chunks.Count)).ToListAsync(ct);
            return Results.Ok(new Page<DocumentDto>(documents, total, start, count));
        });
        group.MapGet("/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Documents.AsNoTracking().Where(x => x.Id == id)
                .Select(x => new DocumentDto(x.Id, x.Name, x.AddedAt, x.Characters, x.Chunks.Count)).SingleOrDefaultAsync(ct) ?? throw ApiFault.NotFound()));
        group.MapPost("", async (CreateDocumentRequest request, HttpContext context, DocumentIngestion ingestion) =>
        {
            var name = DocumentExtraction.DisplayName(request.Name);
            var text = DocumentExtraction.ValidateText(request.Content);
            var document = await ingestion.IndexAsync(name, text, context, context.RequestAborted);
            return Results.Created($"/api/admin/documents/{document.Id:D}", document);
        }).RequireRateLimiting("upload");
        group.MapPost("/file", async (HttpContext context, DocumentExtraction extraction, DocumentIngestion ingestion) =>
        {
            var upload = await MultipartUpload.ReadAsync(context.Request, context.RequestAborted);
            var name = DocumentExtraction.DisplayName(upload.Name ?? upload.Filename, fromFilename: upload.Name is null);
            var text = await extraction.ExtractAsync(upload.Bytes, upload.Filename, context.RequestAborted);
            var document = await ingestion.IndexAsync(name, text, context, context.RequestAborted);
            return Results.Created($"/api/admin/documents/{document.Id:D}", document);
        }).RequireRateLimiting("upload");
        group.MapDelete("/{id:guid}", async (Guid id, HttpContext context, AppDbContext db, AccessControl access, DatabaseWriteGate writes) =>
        {
            using var write = await writes.EnterAsync(context.RequestAborted);
            await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
            await access.RequireAsync(context.User, true, context.RequestAborted);
            var document = await db.Documents.SingleOrDefaultAsync(x => x.Id == id, context.RequestAborted) ?? throw ApiFault.NotFound();
            db.Documents.Remove(document);
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });
    }
}

public sealed class DocumentIngestion(AppDbContext db, IModelClient model, ServerSettings settings,
    AccessControl access, DatabaseWriteGate writes, TimeProvider time)
{
    public async Task<DocumentDto> IndexAsync(string name, string text, HttpContext context, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        try
        {
            await access.RequireAsync(context.User, true, ct);
            var incompatible = await db.Documents.AnyAsync(x => x.EmbeddingModel != settings.EmbeddingModel, ct);
            if (incompatible) throw ApiFault.ModelMismatch();
            var texts = RagEngine.ChunkText(text);
            var vectors = new List<double[]>();
            foreach (var batch in texts.Chunk(32))
            {
                var embedded = await model.EmbedAsync(batch, ct);
                if (embedded.Count != batch.Length) throw new ApiFault(502, "provider_invalid_response", "The model provider returned an unusable response.");
                foreach (var vector in embedded)
                {
                    OpenRouterClient.ValidateVector(vector);
                    if (vectors.Count > 0 && vector.Length != vectors[0].Length) throw ApiFault.ModelMismatch();
                    vectors.Add(vector);
                }
            }
            if (vectors.Count == 0) throw DocumentExtraction.InvalidDocument();
            using var write = await writes.EnterAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await access.RequireAsync(context.User, true, ct);
            if (await db.Documents.AnyAsync(x => x.EmbeddingModel != settings.EmbeddingModel || x.VectorDimensions != vectors[0].Length, ct))
                throw ApiFault.ModelMismatch();
            var document = new Document { Name = name, AddedAt = time.GetUtcNow(), Characters = text.Length, EmbeddingModel = settings.EmbeddingModel, VectorDimensions = vectors[0].Length };
            document.Chunks = texts.Select((chunk, index) => new Chunk { DocumentId = document.Id, Ordinal = index, Text = chunk, VectorJson = JsonSerializer.Serialize(vectors[index], JsonDefaults.Options) }).ToList();
            db.Documents.Add(document);
            await db.SaveChangesAsync(ct);
            ct.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
            return new(document.Id, document.Name, document.AddedAt, document.Characters, document.Chunks.Count);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new ApiFault(504, "provider_timeout", "Document indexing timed out. Try a smaller document."); }
    }
}
