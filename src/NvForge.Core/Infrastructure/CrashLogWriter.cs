using System.Text;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Writes crash reports atomically to disk without throwing during failure handling.
/// </summary>
public static class CrashLogWriter
{
    public const string CrashLogFileName = "last_crash.log";

    public static string GetDefaultCrashLogPath(IEnvironmentPathProvider env)
    {
        ArgumentNullException.ThrowIfNull(env);
        return Path.Combine(env.LocalAppData, "NvForge", CrashLogFileName);
    }

    public static bool WriteAtomicCrashReport(
        string filePath,
        string source,
        Exception? exception,
        string? fallbackDetail = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(filePath) && WindowsFileSystemOperator.IsPathReparsePoint(filePath))
            {
                return false;
            }

            string detail = exception?.ToString()
                ?? (string.IsNullOrWhiteSpace(fallbackDetail) ? "Unknown fatal error." : fallbackDetail);

            var sb = new StringBuilder();
            sb.Append("TimestampUtc: ").AppendLine(DateTimeOffset.UtcNow.ToString("O"));
            sb.Append("Source: ").AppendLine(string.IsNullOrWhiteSpace(source) ? "Unknown" : source.Trim());
            sb.Append("ProcessId: ").AppendLine(Environment.ProcessId.ToString());
            sb.Append("Runtime: ").AppendLine(Environment.Version.ToString());
            sb.AppendLine("Details:");
            sb.AppendLine(detail);

            WindowsFileSystemOperator.WriteTextAtomically(filePath, sb.ToString());
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsFatalOrCorruptedStateException(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or AppDomainUnloadedException
            or BadImageFormatException
            or CannotUnloadAppDomainException
            or InvalidProgramException
            or ThreadAbortException
            or System.Runtime.InteropServices.SEHException;
    }
}
