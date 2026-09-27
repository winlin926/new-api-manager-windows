using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NewApiManager.Wpf.Models;

internal sealed record OfficialRelease(
    string TagName,
    string AssetName,
    string Sha256,
    DateTimeOffset CheckedAtUtc)
{
    private const string RepositoryRoot = "https://github.com/QuantumNous/new-api";

    [JsonIgnore]
    public Uri DownloadUrl => new($"{RepositoryRoot}/releases/download/{Uri.EscapeDataString(TagName)}/{Uri.EscapeDataString(AssetName)}");

    [JsonIgnore]
    public Uri ChecksumUrl => new($"{RepositoryRoot}/releases/download/{Uri.EscapeDataString(TagName)}/checksums-windows.txt");

    [JsonIgnore]
    public bool IsValid => IsValidTag(TagName) &&
        string.Equals(AssetName, $"new-api-{TagName}.exe", StringComparison.Ordinal) &&
        Regex.IsMatch(Sha256 ?? string.Empty, "\\A[A-Fa-f0-9]{64}\\z", RegexOptions.CultureInvariant) &&
        CheckedAtUtc >= DateTimeOffset.UnixEpoch && CheckedAtUtc.Offset == TimeSpan.Zero;

    public void Validate()
    {
        if (!IsValid)
        {
            throw new InvalidDataException("官方发布信息无效。");
        }
    }

    public static bool IsValidTag(string? value)
    {
        if (value is null || !Regex.IsMatch(value,
                "\\Av?(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?\\z",
                RegexOptions.CultureInvariant))
        {
            return false;
        }

        var coreAndPrerelease = value.TrimStart('v').Split('+')[0];
        return coreAndPrerelease.Split(['.', '-']).Where(part => part.All(char.IsAsciiDigit))
            .All(part => long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _));
    }
}
