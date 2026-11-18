using Microsoft.Extensions.Configuration.Memory;

namespace Simple2.Server.Configuration;

internal static class EnvironmentFile
{
    // Add at the lowest priority. Real environment variables and command-line arguments win.
    public static string AddDefaults(ConfigurationManager configuration, string contentRoot)
    {
        var root = contentRoot;
        for (var directory = new DirectoryInfo(contentRoot); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "Simple2.slnx"))) continue;
            root = directory.FullName;
            break;
        }
        // A published application must not accidentally consume an unrelated ancestor application's .env.
        foreach (var candidate in new[] { contentRoot, root }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var file = Path.Combine(candidate, ".env");
            if (!File.Exists(file)) continue;
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = Parse(File.ReadAllLines(file)) });
            return candidate;
        }
        return root;
    }

    internal static Dictionary<string, string?> Parse(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0) throw new InvalidOperationException("Invalid .env assignment; use KEY=value.");
            var key = line[..equals].Trim();
            if (key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new InvalidOperationException("Invalid .env setting name.");
            var value = line[(equals + 1)..].Trim();
            if (value.StartsWith('"') || value.StartsWith('\''))
            {
                if (value.Length < 2 || value[^1] != value[0])
                    throw new InvalidOperationException("Unclosed quoted .env value.");
                value = value[1..^1];
            }
            else
            {
                var comment = value.IndexOf(" #", StringComparison.Ordinal);
                if (comment >= 0) value = value[..comment].TrimEnd();
            }
            values[key] = value;
        }
        return values;
    }
}
