using System.IO;
using System.Text;

namespace NewApiManager.Services;

internal enum LogSourceKind
{
    ServiceLog,
    ManagerLog
}

internal static class LogReaderService
{
    public static IReadOnlyList<string> ListServiceLogFiles(string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory.GetFiles(logDirectory, "*.log")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ThenByDescending(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .Select(info => info.FullName)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static IReadOnlyList<string> ReadTail(string? filePath, int maxLines = 400, int maxBytes = 262_144)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || maxLines <= 0)
        {
            return Array.Empty<string>();
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            var length = stream.Length;
            if (length == 0)
            {
                return Array.Empty<string>();
            }

            var seekOffset = Math.Max(0, length - maxBytes);
            if (seekOffset > 0)
            {
                stream.Seek(seekOffset, SeekOrigin.Begin);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            if (seekOffset > 0)
            {
                // Discard the partial first line when starting mid-file.
                _ = reader.ReadLine();
            }

            var queue = new Queue<string>(Math.Min(maxLines + 1, 512));
            while (reader.ReadLine() is { } line)
            {
                if (queue.Count >= maxLines)
                {
                    queue.Dequeue();
                }

                queue.Enqueue(line);
            }

            return queue.ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
