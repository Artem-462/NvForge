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
/// Executes external OS utilities safely using structured argument lists.
/// </summary>
public interface ISystemCommandRunner
{
    Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}
