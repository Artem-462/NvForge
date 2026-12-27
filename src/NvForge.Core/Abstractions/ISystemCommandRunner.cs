namespace NvForge.Core.Abstractions;

public sealed record CommandExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false)
{
    public bool IsSuccess => ExitCode == 0 && !TimedOut;
}

public interface ISystemCommandRunner
{
    Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    // Raw argument string for tools like msiexec.exe whose PROPERTY="value" syntax breaks under ArgumentList quoting.
    Task<CommandExecutionResult> RunWithRawArgumentsAsync(
        string fileName,
        string rawArguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}
