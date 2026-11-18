using System.Text;
using b2xtranslator.txt;
using Simple2.Contracts;
using UglyToad.PdfPig;

namespace Simple2.Server.Documents;

internal static class ExtractionWorker
{
    // Invoked before host/configuration initialization. Inputs/outputs are random private paths owned by the parent.
    public static async Task<int> RunAsync(string input, string output)
    {
        try
        {
            if (!File.Exists(input) || new FileInfo(input).Length > PublicLimits.MaximumFileBytes) return 2;
            string text;
            if (Path.GetExtension(input) == ".doc")
            {
                var header = new byte[8];
                await using (var file = File.OpenRead(input)) await file.ReadExactlyAsync(header);
                if (!header.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 })) return 2;
                text = DocTextExtractor.ExtractTextFromFile(input);
            }
            else if (Path.GetExtension(input) == ".pdf")
            {
                using var pdf = PdfDocument.Open(input, new ParsingOptions { UseLenientParsing = false });
                if (pdf.NumberOfPages > 1000 || pdf.IsEncrypted) return 2;
                var builder = new StringBuilder();
                for (var page = 1; page <= pdf.NumberOfPages; page++)
                {
                    builder.AppendLine(pdf.GetPage(page).Text);
                    if (builder.Length > PublicLimits.MaximumDocumentCharacters) return 2;
                }
                text = builder.ToString();
            }
            else return 2;
            text = DocumentExtraction.ValidateText(text);
            await File.WriteAllTextAsync(output, text, new UTF8Encoding(false));
            return 0;
        }
        catch { return 2; } // No parser diagnostics, uploaded text, or paths on stdout/stderr.
    }
}
