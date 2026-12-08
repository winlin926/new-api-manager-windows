using System.Globalization;

namespace NewApiManager.Models;

internal sealed record BackupEntry(
    string BaseName,
    string VersionLabel,
    DateTime CreatedAtLocal,
    long TotalSizeBytes,
    bool HasDatabaseSnapshot,
    bool HasPreservedMigratedDatabase,
    IReadOnlyList<string> FilePaths)
{
    public string CreatedAtText => CreatedAtLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string SizeText => FormatBytes(TotalSizeBytes);
    public string BadgeText => HasPreservedMigratedDatabase
        ? "含迁移库快照（受保护）"
        : HasDatabaseSnapshot
            ? "程序 + 数据库"
            : "仅可执行文件";

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            bytes = 0;
        }

        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:0.0} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024d * 1024d):0.0} MB";
        }

        return $"{bytes / (1024d * 1024d * 1024d):0.00} GB";
    }
}
