using System.IO;
using System.Text.RegularExpressions;

namespace NewApiManager.Wpf.Infrastructure;

internal static partial class ChecksumManifest
{
    [GeneratedRegex(@"(?<![A-Fa-f0-9])([A-Fa-f0-9]{64})(?![A-Fa-f0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    public static bool TryGetSha256(string manifest, string assetName, out string checksum)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetName);
        checksum = string.Empty;

        using var reader = new StringReader(manifest ?? string.Empty);
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains(assetName, StringComparison.Ordinal))
            {
                continue;
            }

            var match = Sha256Pattern().Match(line);
            if (!match.Success)
            {
                continue;
            }

            checksum = match.Groups[1].Value.ToUpperInvariant();
            return true;
        }

        return false;
    }

    public static bool IsExpectedChecksum(string expectedChecksum, string actualChecksum)
    {
        return string.Equals(expectedChecksum, actualChecksum, StringComparison.OrdinalIgnoreCase);
    }
}
