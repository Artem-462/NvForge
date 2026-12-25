using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Launches user-requested processes, folders, and HTTPS links via Windows shell.
/// </summary>
public sealed class WindowsShellLauncher : IShellLauncher
{
    private const string LogCategory = "ShellLauncher";
    private const int ErrorCancelledWin32 = 1223;

    private readonly IDiagnosticLogger? _logger;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;

    public WindowsShellLauncher(IDiagnosticLogger? logger = null)
        : this(logger, Process.Start)
    {
    }

    public WindowsShellLauncher(
        IDiagnosticLogger? logger,
        Func<ProcessStartInfo, Process?> processStarter)
    {
        _logger = logger;
        _processStarter = processStarter ?? throw new ArgumentNullException(nameof(processStarter));
    }

    /// <summary>
    /// Formats process arguments into a Windows CommandLineToArgvW-compatible string for UseShellExecute = true.
    /// </summary>
    public static string FormatShellArguments(IReadOnlyList<string>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(arguments.Count);
        foreach (string? arg in arguments)
        {
            if (arg is null)
            {
                continue;
            }

            parts.Add(QuoteArgumentIfNeeded(arg));
        }

        return parts.Count == 0 ? string.Empty : string.Join(' ', parts);
    }

    /// <summary>
    /// Builds a valid ProcessStartInfo without mixing UseShellExecute = true and ArgumentList.
    /// </summary>
    public static ProcessStartInfo BuildProcessStartInfo(
        string fileName,
        IReadOnlyList<string>? arguments,
        string? workingDirectory = null,
        bool runAsAdmin = false,
        bool useShellExecute = true)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("File name cannot be empty.", nameof(fileName));
        }

        // Verb = "runas" requires UseShellExecute = true on Windows.
        bool effectiveUseShellExecute = useShellExecute || runAsAdmin;

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = effectiveUseShellExecute
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (runAsAdmin)
        {
            startInfo.Verb = "runas";
        }

        if (arguments is { Count: > 0 })
        {
            if (effectiveUseShellExecute)
            {
                startInfo.Arguments = FormatShellArguments(arguments);
            }
            else
            {
                foreach (string? arg in arguments)
                {
                    if (arg is not null)
                    {
                        startInfo.ArgumentList.Add(arg);
                    }
                }
            }
        }

        return startInfo;
    }

    public bool LaunchProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        bool runAsAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            _logger?.LogWarning(LogCategory, "LaunchProcess aborted: file name is empty.");
            return false;
        }

        try
        {
            ProcessStartInfo startInfo = BuildProcessStartInfo(
                fileName,
                arguments,
                workingDirectory,
                runAsAdmin,
                useShellExecute: runAsAdmin);

            using Process? _ = _processStarter(startInfo);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelledWin32)
        {
            _logger?.LogWarning(LogCategory, $"Process launch cancelled by user (UAC) for '{fileName}': {ex.Message}");
            return false;
        }
        catch (Win32Exception ex)
        {
            _logger?.LogError(LogCategory, $"Failed to launch '{fileName}' (Win32 {ex.NativeErrorCode}): {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            _logger?.LogError(LogCategory, $"Failed to launch '{fileName}': {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> LaunchProcessAndWaitForExitAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        bool runAsAdmin = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            _logger?.LogWarning(LogCategory, "LaunchProcess aborted: file name is empty.");
            return false;
        }

        try
        {
            ProcessStartInfo startInfo = BuildProcessStartInfo(
                fileName,
                arguments,
                workingDirectory,
                runAsAdmin,
                useShellExecute: runAsAdmin);

            using Process? proc = _processStarter(startInfo);
            if (proc is not null)
            {
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelledWin32)
        {
            _logger?.LogWarning(LogCategory, $"Process launch cancelled by user (UAC) for '{fileName}': {ex.Message}");
            return false;
        }
        catch (Win32Exception ex)
        {
            _logger?.LogError(LogCategory, $"Failed to launch '{fileName}' (Win32 {ex.NativeErrorCode}): {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            _logger?.LogError(LogCategory, $"Failed to launch '{fileName}': {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public bool OpenFolder(string folderPath)
    {
        if (!TryValidateLocalDirectoryPath(folderPath, out string fullPath))
        {
            _logger?.LogWarning(LogCategory, $"OpenFolder rejected invalid or non-local directory ('{folderPath}').");
            return false;
        }

        try
        {
            ProcessStartInfo startInfo = BuildProcessStartInfo(
                WindowsSystemPaths.Explorer,
                [fullPath],
                useShellExecute: false);

            using Process? _ = _processStarter(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(LogCategory, $"Failed to open folder '{fullPath}': {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryValidateLocalDirectoryPath(string? folderPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        string trimmed = folderPath.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        if (trimmed.StartsWith('/') ||
            trimmed.StartsWith('-') ||
            trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsLocalDriveRooted(trimmed))
        {
            return false;
        }

        try
        {
            string candidate = Path.GetFullPath(trimmed);
            if (!IsLocalDriveRooted(candidate) || !Directory.Exists(candidate))
            {
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLocalDriveRooted(string path) =>
        path.Length >= 3 &&
        char.IsAsciiLetter(path[0]) &&
        path[1] == ':' &&
        (path[2] == '\\' || path[2] == '/');

    public bool OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogWarning(LogCategory, $"OpenUrl rejected non-HTTPS or invalid URL '{url}'.");
            return false;
        }

        try
        {
            ProcessStartInfo startInfo = BuildProcessStartInfo(
                uri.AbsoluteUri,
                arguments: null,
                useShellExecute: true);

            using Process? _ = _processStarter(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(LogCategory, $"Failed to open URL '{uri.AbsoluteUri}': {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static string QuoteArgumentIfNeeded(string argument)
    {
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = false;
        foreach (char c in argument)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length + 4);
        sb.Append('"');

        int backslashCount = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashCount++;
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', backslashCount * 2 + 1);
                sb.Append('"');
                backslashCount = 0;
                continue;
            }

            if (backslashCount > 0)
            {
                sb.Append('\\', backslashCount);
                backslashCount = 0;
            }

            sb.Append(c);
        }

        if (backslashCount > 0)
        {
            sb.Append('\\', backslashCount * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }
}
