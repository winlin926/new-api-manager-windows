using System.IO;
using System.Text.RegularExpressions;

namespace NewApiManager.Wpf.Infrastructure;

internal static partial class ChecksumManifest
{
    [GeneratedRegex(@"\A([A-Fa-f0-9]{64})[ \t]+\*?([^\r\n]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    public static bool TryGetSha256(string manifest, string assetName, out string checksum)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetName);
        checksum = string.Empty;

        using var reader = new StringReader(manifest ?? string.Empty);
        while (reader.ReadLine() is { } line)
        {
            var match = Sha256Pattern().Match(line);
            if (!match.Success || !string.Equals(match.Groups[2].Value, assetName, StringComparison.Ordinal))
            {
                continue;
            }

            if (checksum.Length > 0)
            {
                checksum = string.Empty;
                return false;
            }

            checksum = match.Groups[1].Value.ToUpperInvariant();
        }

        return checksum.Length > 0;
    }

    public static bool IsExpectedChecksum(string expectedChecksum, string actualChecksum)
    {
        return string.Equals(expectedChecksum, actualChecksum, StringComparison.OrdinalIgnoreCase);
    }
}
