using System.Buffers.Binary;
using System.IO.Compression;
using b2xtranslator.StructuredStorage.Writer;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Documents;
using Simple2.Server.Infrastructure;
using Simple2.Server.Rag;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Simple2.Server.Tests;

public sealed class DocumentTests
{
    [Fact]
    public async Task Text_ingestion_is_atomic_chunked_batched_and_catalog_is_bounded()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var text = string.Concat(Enumerable.Repeat("This is a distinctive structural-test paragraph. ", 1600));
        var document = await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Fixture", text)));
        Assert.Equal(text.Trim().Length, document.Characters);
        Assert.True(document.Chunks > 32);
        Assert.Equal((int)Math.Ceiling(document.Chunks / 32d), app.Model.EmbedCalls);
        var row = await app.InDbAsync(db => db.Documents.Include(x => x.Chunks).SingleAsync());
        Assert.Equal("structural-test-embedding", row.EmbeddingModel);
        Assert.Equal(3, row.VectorDimensions);
        Assert.Equal(Enumerable.Range(0, document.Chunks), row.Chunks.OrderBy(x => x.Ordinal).Select(x => x.Ordinal));
        Assert.All(row.Chunks, x => Assert.True(x.Text.Length <= 1200));
        var list = await Browser.ReadAsync<Page<DocumentDto>>(await admin.Http.GetAsync("/api/admin/documents?limit=1"));
        Assert.Single(list.Items);
        Assert.Equal(document, await Browser.ReadAsync<DocumentDto>(await admin.Http.GetAsync($"/api/admin/documents/{document.Id}")));
        var json = await (await admin.Http.GetAsync("/api/admin/documents")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("vector", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("distinctive structural-test paragraph", json);
        await Browser.ErrorAsync(await admin.Http.GetAsync("/api/admin/documents?offset=-1"), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task Failed_embeddings_leave_no_partial_document_or_chunks()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var calls = 0;
        app.Model.OnEmbed = (inputs, _) =>
        {
            if (++calls == 2) throw new ApiFault(502, "provider_error", "Simulated embedding failure.");
            return Task.FromResult<IReadOnlyList<double[]>>(inputs.Select(_ => new double[] { 1, 2, 3 }).ToArray());
        };
        await Browser.ErrorAsync(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Fixture", new string('a', 40_000))), HttpStatusCode.BadGateway, "provider_error");
        Assert.Equal(0, await app.InDbAsync(db => db.Documents.CountAsync()));
        Assert.Equal(0, await app.InDbAsync(db => db.Chunks.CountAsync()));
    }

    [Fact]
    public async Task Embedding_dimension_mismatch_prevents_ingestion_and_chat_until_corpus_is_reindexed()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var original = await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Original", "Original corpus passage.")));
        app.Model.Dimensions = 4;
        await Browser.ErrorAsync(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Other", "Other passage.")), HttpStatusCode.Conflict, "embedding_model_mismatch");
        var conversation = await admin.CreateConversationAsync();
        await Browser.ErrorAsync(await admin.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0)), HttpStatusCode.Conflict, "embedding_model_mismatch");
        Assert.Equal(1, await app.InDbAsync(db => db.Documents.CountAsync()));
        Assert.Equal(0, await app.InDbAsync(db => db.Messages.CountAsync()));
        Assert.Equal(0, app.Model.CompletionCalls);
        await admin.Http.DeleteAsync($"/api/admin/documents/{original.Id}");
        Assert.Equal(HttpStatusCode.Created, (await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Reindexed", "Compatible again."))).StatusCode);
    }

    [Fact]
    public async Task Model_setting_change_after_restart_is_a_conflict_before_any_paid_call()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Simple2.Tests", Guid.NewGuid().ToString("N"));
        await using (var first = new TestApp(directory, cleanup: false))
        {
            using var admin = await AdminAsync(first);
            await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Original", "Indexed with original model.")));
        }
        await using var restarted = new TestApp(directory, new() { ["EMBEDDING_MODEL"] = "different-model" });
        using var browser = await restarted.BrowserAsync();
        await browser.LoginAsync("admin@example.test");
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Other", "Other passage.")), HttpStatusCode.Conflict, "embedding_model_mismatch");
        var conversation = await browser.CreateConversationAsync();
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0)), HttpStatusCode.Conflict, "embedding_model_mismatch");
        Assert.Equal(0, restarted.Model.EmbedCalls);
    }

    [Fact]
    public async Task Concurrent_incompatible_indexes_are_rechecked_inside_the_commit_transaction()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var entered = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Model.OnEmbed = async (inputs, ct) =>
        {
            var dimensions = inputs[0].StartsWith("alpha", StringComparison.Ordinal) ? 3 : 4;
            if (Interlocked.Increment(ref entered) == 2) release.TrySetResult();
            await release.Task.WaitAsync(ct);
            return inputs.Select(_ => Enumerable.Repeat(1d, dimensions).ToArray()).ToArray();
        };
        var responses = await Task.WhenAll(
            admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Alpha", "alpha fixture.")),
            admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Beta", "beta fixture.")));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(1, await app.InDbAsync(db => db.Documents.CountAsync()));
        Assert.Equal(1, await app.InDbAsync(db => db.Chunks.CountAsync()));
    }

    [Fact]
    public async Task Deleting_old_corpus_while_new_embedding_runs_keeps_commit_metadata_consistent()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var original = await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Old", "Old dimensions.")));
        app.Model.Dimensions = 4;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Model.OnEmbed = async (inputs, ct) => { entered.SetResult(); await release.Task.WaitAsync(ct); return inputs.Select(_ => new double[] { 1, 2, 3, 4 }).ToArray(); };
        var indexing = admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("New", "New dimensions."));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Http.DeleteAsync($"/api/admin/documents/{original.Id}")).StatusCode);
        release.SetResult();
        Assert.Equal(HttpStatusCode.Created, (await indexing).StatusCode);
        Assert.Equal(4, (await app.InDbAsync(db => db.Documents.SingleAsync())).VectorDimensions);
    }

    [Fact]
    public async Task Demotion_during_long_embedding_does_not_commit_or_return_indexed_content()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Model.OnEmbed = async (inputs, ct) => { entered.SetResult(); await release.Task.WaitAsync(ct); return inputs.Select(_ => new double[] { 1, 2, 3 }).ToArray(); };
        var indexing = admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Private fixture", "Must not be committed."));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await app.SetGrantAsync("admin@example.test", Role.Regular);
        release.SetResult();
        await Browser.ErrorAsync(await indexing, HttpStatusCode.Forbidden, "admin_required");
        Assert.Equal(0, await app.InDbAsync(db => db.Documents.CountAsync()));
        Assert.Equal(0, await app.InDbAsync(db => db.Chunks.CountAsync()));
    }

    [Theory]
    [InlineData("fixture.txt")]
    [InlineData("fixture.md")]
    [InlineData("fixture.doc")]
    [InlineData("fixture.docx")]
    [InlineData("fixture.pdf")]
    public async Task Supported_text_files_extract_and_only_chunks_are_retained(string filename)
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        const string text = "The distinctive upload phrase is moonstone.";
        var bytes = Path.GetExtension(filename) switch
        {
            ".docx" => Docx("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>" + text + "</w:t></w:r></w:p></w:body></w:document>"),
            ".pdf" => Pdf(text),
            ".doc" => LegacyDoc(text),
            _ => Encoding.UTF8.GetBytes(text)
        };
        var document = await Browser.ReadAsync<DocumentDto>(await UploadAsync(admin, bytes, "../../" + filename));
        Assert.Equal(filename, document.Name);
        Assert.Equal(1, document.Chunks);
        Assert.Contains(text, (await app.InDbAsync(db => db.Chunks.SingleAsync())).Text);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(app.PrivateDirectory, "tmp")));
        Assert.False(File.Exists(Path.Combine(app.PrivateDirectory, filename)));
    }

    [Theory]
    [InlineData("fixture.exe")]
    [InlineData("fixture.doc")]
    [InlineData("fixture.docx")]
    [InlineData("fixture.pdf")]
    public async Task Unsupported_or_corrupt_uploads_are_rejected_before_embeddings(string filename)
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var response = await UploadAsync(admin, "not a valid document"u8.ToArray(), filename);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, app.Model.EmbedCalls);
        Assert.Equal(0, await app.InDbAsync(db => db.Documents.CountAsync()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(app.PrivateDirectory, "tmp")));
    }

    [Fact]
    public async Task Image_only_pdf_and_oversized_file_are_rejected_without_provider_calls()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        await Browser.ErrorAsync(await UploadAsync(admin, Pdf(null), "scan.pdf"), HttpStatusCode.BadRequest, "invalid_document");
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(admin, new byte[PublicLimits.MaximumFileBytes + 1], "oversized.txt")).StatusCode);
        Assert.Equal(0, app.Model.EmbedCalls);
    }

    [Fact]
    public async Task Xml_entities_zip_expansion_and_extracted_character_limits_are_enforced()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        var malicious = Docx("<!DOCTYPE x [<!ENTITY xxe SYSTEM 'file:///not-allowed'>]><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:t>&xxe;</w:t></w:document>");
        await Browser.ErrorAsync(await UploadAsync(admin, malicious, "entity.docx"), HttpStatusCode.BadRequest, "invalid_document");
        var tooLong = Docx("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:t>" + new string('a', 250_001) + "</w:t></w:document>");
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(admin, tooLong, "long.docx")).StatusCode);
        var bomb = Docx(new string('a', 8_000_001));
        await Browser.ErrorAsync(await UploadAsync(admin, bomb, "expansion.docx"), HttpStatusCode.BadRequest, "invalid_document");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Long", new string('a', 250_001)))).StatusCode);
        Assert.Equal(0, app.Model.EmbedCalls);
    }

    [Fact]
    public async Task Per_user_upload_throttling_returns_retry_after_without_an_extra_model_call()
    {
        await using var app = new TestApp(settings: new()
        {
            ["RATE_LIMIT_UPLOAD_PERMITS"] = "2", ["RATE_LIMIT_UPLOAD_WINDOW_SECONDS"] = "180"
        });
        using var admin = await AdminAsync(app);
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("", ""))).StatusCode);
        var response = await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Valid", "Not sent to provider after rate limit."));
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 120, 180);
        await Browser.ErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.Equal(0, app.Model.EmbedCalls);
    }

    [Fact]
    public void Chunk_overlap_name_sanitizing_and_public_limits_are_consistent()
    {
        var text = string.Concat(Enumerable.Range(0, 2600).Select(i => (char)('a' + i % 26)));
        var chunks = RagEngine.ChunkText(text);
        Assert.Equal(3, chunks.Count);
        Assert.Equal(chunks[0][1000..1200], chunks[1][..200]);
        Assert.Equal("evil_name.txt", DocumentExtraction.DisplayName("../../evil<name.txt", true));
        Assert.Throws<ApiFault>(() => DocumentExtraction.DisplayName(new string('a', 121)));
        Assert.Throws<ApiFault>(() => DocumentExtraction.ValidateText("binary\0text"));
        Assert.Equal(10_000_000, PublicLimits.MaximumFileBytes);
    }

    [Fact]
    public async Task Encrypted_legacy_doc_is_rejected_without_retained_originals()
    {
        await using var app = new TestApp();
        using var admin = await AdminAsync(app);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Browser.ErrorAsync(await UploadAsync(admin, LegacyDoc("Encrypted fixture.", encrypted: true), "encrypted.doc"), HttpStatusCode.BadRequest, "invalid_document");
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(app.PrivateDirectory, "tmp")));
        }
        Assert.Equal(0, app.Model.EmbedCalls);
    }

    // A generated, single-piece Word 95 OLE fixture. No legacy application/corpus file is copied.
    internal static byte[] LegacyDoc(string text, bool encrypted = false)
    {
        var content = Encoding.ASCII.GetBytes(text + "\r");
        var word = new byte[512 + content.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(word, 0xA5EC);
        BinaryPrimitives.WriteUInt16LittleEndian(word.AsSpan(2), 101); // Word 95 nFib
        BinaryPrimitives.WriteUInt16LittleEndian(word.AsSpan(6), 0x0409);
        BinaryPrimitives.WriteUInt16LittleEndian(word.AsSpan(10), encrypted ? (ushort)0x0100 : (ushort)0);
        BinaryPrimitives.WriteInt32LittleEndian(word.AsSpan(24), 512); // fcMin
        BinaryPrimitives.WriteInt32LittleEndian(word.AsSpan(28), word.Length); // fcMac
        BinaryPrimitives.WriteInt32LittleEndian(word.AsSpan(76), content.Length); // ccpText
        content.CopyTo(word, 512);
        var storage = new StructuredStorageWriter();
        using var stream = new MemoryStream(word);
        storage.RootDirectoryEntry.AddStreamDirectoryEntry("WordDocument", stream);
        using var output = new MemoryStream();
        storage.write(output);
        return output.ToArray();
    }

    internal static byte[] Docx(string xml)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open(), new UTF8Encoding(false));
            writer.Write(xml);
        }
        return stream.ToArray();
    }
    internal static byte[] Pdf(string? text)
    {
        using var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(300, 300);
        if (text is not null) page.AddText(text, 10, new PdfPoint(10, 150), builder.AddStandard14Font(Standard14Font.Helvetica));
        return builder.Build();
    }
    internal static async Task<HttpResponseMessage> UploadAsync(Browser browser, byte[] bytes, string filename)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", filename);
        return await browser.Http.PostAsync("/api/admin/documents/file", form);
    }
    private static async Task<Browser> AdminAsync(TestApp app)
    {
        await app.SeedUserAsync("admin@example.test");
        var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        return admin;
    }
}
