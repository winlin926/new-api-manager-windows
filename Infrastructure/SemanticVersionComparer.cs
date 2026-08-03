namespace NewApiManager.Wpf.Infrastructure;

internal static class SemanticVersionComparer
{
    public static int Compare(string? left, string? right)
    {
        var leftVersion = ParsedVersion.Parse(left);
        var rightVersion = ParsedVersion.Parse(right);

        var numericCount = Math.Max(leftVersion.Numbers.Length, rightVersion.Numbers.Length);
        for (var index = 0; index < numericCount; index++)
        {
            var leftPart = index < leftVersion.Numbers.Length ? leftVersion.Numbers[index] : 0;
            var rightPart = index < rightVersion.Numbers.Length ? rightVersion.Numbers[index] : 0;
            var comparison = leftPart.CompareTo(rightPart);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        if (leftVersion.PreRelease.Length == 0 && rightVersion.PreRelease.Length == 0)
        {
            return 0;
        }

        if (leftVersion.PreRelease.Length == 0)
        {
            return 1;
        }

        if (rightVersion.PreRelease.Length == 0)
        {
            return -1;
        }

        var preReleaseCount = Math.Max(leftVersion.PreRelease.Length, rightVersion.PreRelease.Length);
        for (var index = 0; index < preReleaseCount; index++)
        {
            if (index >= leftVersion.PreRelease.Length)
            {
                return -1;
            }

            if (index >= rightVersion.PreRelease.Length)
            {
                return 1;
            }

            var comparison = CompareIdentifier(leftVersion.PreRelease[index], rightVersion.PreRelease[index]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftIsNumber = long.TryParse(left, out var leftNumber);
        var rightIsNumber = long.TryParse(right, out var rightNumber);

        if (leftIsNumber && rightIsNumber)
        {
            return leftNumber.CompareTo(rightNumber);
        }

        if (leftIsNumber)
        {
            return -1;
        }

        if (rightIsNumber)
        {
            return 1;
        }

        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ParsedVersion(long[] Numbers, string[] PreRelease)
    {
        public static ParsedVersion Parse(string? value)
        {
            var normalized = (value ?? string.Empty).Trim();
            if (normalized.StartsWith('v') || normalized.StartsWith('V'))
            {
                normalized = normalized[1..];
            }

            var buildSeparator = normalized.IndexOf('+');
            if (buildSeparator >= 0)
            {
                normalized = normalized[..buildSeparator];
            }

            var preReleaseSeparator = normalized.IndexOf('-');
            var core = preReleaseSeparator >= 0 ? normalized[..preReleaseSeparator] : normalized;
            var preRelease = preReleaseSeparator >= 0
                ? normalized[(preReleaseSeparator + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();

            var numbers = core.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => long.TryParse(part, out var parsed) ? parsed : 0)
                .ToArray();

            return new ParsedVersion(numbers.Length == 0 ? [0] : numbers, preRelease);
        }
    }
}
