namespace NvForge.Core.Abstractions;

/// <summary>
/// Captures the result of an external command invocation.
/// </summary>
public sealed record CommandExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false)
{
    public bool IsSuccess => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Executes external OS utilities with timeout and output capture.
/// </summary>
public interface ISystemCommandRunner
{
    Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes an external command with a pre-validated raw argument string for Windows tools
    /// such as msiexec.exe whose PROPERTY="value" syntax breaks under ArgumentList outer quoting.
    /// </summary>
    Task<CommandExecutionResult> RunWithRawArgumentsAsync(
        string fileName,
        string rawArguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}
