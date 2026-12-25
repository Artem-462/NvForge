using System.Globalization;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Manages NVIDIA telemetry opt-out preference, NvTelemetryContainer service, and allowlisted NvTmRep*/NvTmMon* scheduled tasks.
/// </summary>
public sealed class TelemetryTweak
{
    public const string NvCplClientPath = @"SOFTWARE\NVIDIA Corporation\NvControlPanel2\Client";
    public const string OptInOrOutValueName = "OptInOrOutPreference";
    public const string TelemetryServiceName = "NvTelemetryContainer";

    private static readonly string[] AllowedTelemetryTaskPrefixes = ["NvTmRep", "NvTmMon"];

    private readonly IRegistryOperator _registry;
    private readonly IServiceOperator _services;
    private readonly IScheduledTaskOperator _tasks;
    private readonly IDiagnosticLogger _logger;

    public TelemetryTweak(
        IRegistryOperator registry,
        IServiceOperator services,
        IScheduledTaskOperator tasks,
        IDiagnosticLogger logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static bool IsAllowedTelemetryTask(string? taskPath, string? taskName = null)
    {
        if (string.IsNullOrWhiteSpace(taskPath) ||
            taskPath.Contains("..", StringComparison.Ordinal) ||
            taskPath.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        string normalized = taskPath.Trim();
        if (!normalized.StartsWith('\\'))
        {
            normalized = "\\" + normalized;
        }

        int lastSlash = normalized.LastIndexOf('\\');
        string folder = lastSlash <= 0 ? "\\" : normalized[..lastSlash];
        string leaf = lastSlash < normalized.Length - 1 ? normalized[(lastSlash + 1)..] : string.Empty;

        if (string.IsNullOrWhiteSpace(leaf))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(taskName) &&
            !string.Equals(leaf, taskName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(folder, "\\", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(folder, @"\NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return AllowedTelemetryTaskPrefixes.Any(prefix =>
            leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<TelemetryTweakState> InspectAsync(CancellationToken cancellationToken = default)
    {
        int? optPref = ReadInt(_registry.GetValue(RegistryHiveKind.LocalMachine, NvCplClientPath, OptInOrOutValueName));

        WindowsServiceInfo? svc = _services.GetService(TelemetryServiceName);
        bool servicePresent = svc is not null;
        string svcState = svc?.State ?? "NotInstalled";
        string svcStartMode = svc?.StartMode ?? "NotInstalled";

        IReadOnlyList<ScheduledTaskEntry> allTasks =
            await _tasks.EnumerateTasksAsync(cancellationToken).ConfigureAwait(false);

        var telemetryTasks = new List<TelemetryTaskState>();
        foreach (ScheduledTaskEntry task in allTasks)
        {
            if (!IsAllowedTelemetryTask(task.TaskPath, task.TaskName))
            {
                continue;
            }

            bool isDisabled = string.Equals(task.State, "Disabled", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(task.State, "1", StringComparison.OrdinalIgnoreCase);

            telemetryTasks.Add(new TelemetryTaskState(
                task.TaskPath,
                task.TaskName,
                task.State,
                isDisabled));
        }

        bool optedOutByReg = optPref == 0;
        bool serviceDisabled = !servicePresent ||
                               (string.Equals(svcStartMode, "Disabled", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(svcState, "Stopped", StringComparison.OrdinalIgnoreCase));
        bool tasksDisabled = telemetryTasks.Count == 0 || telemetryTasks.All(t => t.IsDisabled);

        bool isOptedOut = optedOutByReg && serviceDisabled && tasksDisabled;

        return new TelemetryTweakState(
            isOptedOut,
            optPref,
            servicePresent,
            svcState,
            svcStartMode,
            telemetryTasks);
    }

    public async Task<bool> ApplyAsync(
        bool disableTelemetry,
        bool isDryRun,
        CancellationToken cancellationToken = default,
        TelemetryTweakState? preScannedState = null)
    {
        TelemetryTweakState current = preScannedState ?? await InspectAsync(cancellationToken).ConfigureAwait(false);
        int targetRegValue = disableTelemetry ? 0 : 1;
        bool changed = false;

        var failedOperations = new List<string>();

        if (current.RawOptInOrOutPreference != targetRegValue)
        {
            changed = true;
            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.Telemetry",
                    $"[DRY-RUN] Would set HKLM\\{NvCplClientPath}\\{OptInOrOutValueName} = {targetRegValue}.");
            }
            else
            {
                _registry.SetDwordValue(RegistryHiveKind.LocalMachine, NvCplClientPath, OptInOrOutValueName, targetRegValue);
                _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Set {OptInOrOutValueName} = {targetRegValue}.");
            }
        }

        foreach (TelemetryTaskState task in current.Tasks)
        {
            if (!IsAllowedTelemetryTask(task.TaskPath, task.TaskName))
            {
                continue;
            }

            bool desiredEnabled = !disableTelemetry;
            if (task.IsDisabled == disableTelemetry)
            {
                continue;
            }

            changed = true;
            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.Telemetry",
                    $"[DRY-RUN] Would {(desiredEnabled ? "enable" : "disable")} scheduled task '{task.TaskPath}'.");
            }
            else
            {
                bool ok = await _tasks.SetTaskEnabledAsync(task.TaskPath, desiredEnabled, cancellationToken).ConfigureAwait(false);
                if (ok)
                {
                    _logger.LogInfo(
                        "SafeTweaks.Telemetry",
                        $"[OK] {(desiredEnabled ? "Enabled" : "Disabled")} scheduled task '{task.TaskPath}'.");
                }
                else
                {
                    string err = $"Failed to update scheduled task '{task.TaskPath}'.";
                    failedOperations.Add(err);
                    _logger.LogWarning("SafeTweaks.Telemetry", err);
                }
            }
        }

        if (current.ServicePresent)
        {
            if (disableTelemetry)
            {
                if (!string.Equals(current.ServiceState, "Stopped", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(current.ServiceStartMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                    if (isDryRun)
                    {
                        _logger.LogInfo(
                            "SafeTweaks.Telemetry",
                            $"[DRY-RUN] Would stop and disable service '{TelemetryServiceName}'.");
                    }
                    else
                    {
                        bool stopped = await _services.StopServiceAsync(TelemetryServiceName, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                        bool configured = await _services.SetServiceStartModeAsync(TelemetryServiceName, "Disabled", cancellationToken).ConfigureAwait(false);
                        if (stopped && configured)
                        {
                            _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Stopped and disabled service '{TelemetryServiceName}'.");
                        }
                        else
                        {
                            string err = $"Failed to stop/disable service '{TelemetryServiceName}' (stop={stopped}, config={configured}).";
                            failedOperations.Add(err);
                            _logger.LogWarning("SafeTweaks.Telemetry", err);
                        }
                    }
                }
            }
            else
            {
                if (string.Equals(current.ServiceStartMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                    if (isDryRun)
                    {
                        _logger.LogInfo(
                            "SafeTweaks.Telemetry",
                            $"[DRY-RUN] Would set service '{TelemetryServiceName}' start mode to Auto.");
                    }
                    else
                    {
                        bool configured = await _services.SetServiceStartModeAsync(TelemetryServiceName, "Auto", cancellationToken).ConfigureAwait(false);
                        if (configured)
                        {
                            _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Restored service '{TelemetryServiceName}' start mode to Auto.");
                        }
                        else
                        {
                            string err = $"Failed to restore service '{TelemetryServiceName}' start mode to Auto.";
                            failedOperations.Add(err);
                            _logger.LogWarning("SafeTweaks.Telemetry", err);
                        }
                    }
                }
            }
        }

        if (failedOperations.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", failedOperations));
        }

        return changed;
    }

    public async Task<bool> RestoreFromBaselineAsync(
        TweakBaselineSnapshot baseline,
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        bool changed = false;
        var failedOperations = new List<string>();

        int? currentReg = ReadInt(_registry.GetValue(RegistryHiveKind.LocalMachine, NvCplClientPath, OptInOrOutValueName));
        if (currentReg != baseline.OriginalTelemetryOptInOrOut)
        {
            changed = true;
            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.Telemetry",
                    baseline.OriginalTelemetryOptInOrOut.HasValue
                        ? $"[DRY-RUN] Would restore {OptInOrOutValueName} = {baseline.OriginalTelemetryOptInOrOut.Value}."
                        : $"[DRY-RUN] Would delete {OptInOrOutValueName} to restore baseline.");
            }
            else if (baseline.OriginalTelemetryOptInOrOut.HasValue)
            {
                _registry.SetDwordValue(RegistryHiveKind.LocalMachine, NvCplClientPath, OptInOrOutValueName, baseline.OriginalTelemetryOptInOrOut.Value);
                _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Restored {OptInOrOutValueName} = {baseline.OriginalTelemetryOptInOrOut.Value}.");
            }
            else
            {
                _registry.DeleteValue(RegistryHiveKind.LocalMachine, NvCplClientPath, OptInOrOutValueName);
                _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Deleted {OptInOrOutValueName} to restore baseline.");
            }
        }

        if (baseline.TelemetryTasks.Count > 0)
        {
            IReadOnlyList<ScheduledTaskEntry> installedTasks =
                await _tasks.EnumerateTasksAsync(cancellationToken).ConfigureAwait(false);
            var installedTaskPaths = new HashSet<string>(
                installedTasks.Select(t => t.TaskPath),
                StringComparer.OrdinalIgnoreCase);

            foreach (TelemetryTaskBaselineEntry taskEntry in baseline.TelemetryTasks)
            {
                if (!IsAllowedTelemetryTask(taskEntry.TaskPath) ||
                    !installedTaskPaths.Contains(taskEntry.TaskPath))
                {
                    continue;
                }

                bool desiredEnabled = !taskEntry.WasDisabled;
                changed = true;
                if (isDryRun)
                {
                    _logger.LogInfo(
                        "SafeTweaks.Telemetry",
                        $"[DRY-RUN] Would restore task '{taskEntry.TaskPath}' enabled={desiredEnabled}.");
                }
                else
                {
                    bool ok = await _tasks.SetTaskEnabledAsync(taskEntry.TaskPath, desiredEnabled, cancellationToken).ConfigureAwait(false);
                    if (ok)
                    {
                        _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Restored task '{taskEntry.TaskPath}' enabled={desiredEnabled}.");
                    }
                    else
                    {
                        string err = $"Failed to restore scheduled task '{taskEntry.TaskPath}'.";
                        failedOperations.Add(err);
                        _logger.LogWarning("SafeTweaks.Telemetry", err);
                    }
                }
            }
        }

        if (baseline.TelemetryServiceWasPresent && _services.GetService(TelemetryServiceName) is not null)
        {
            string targetStartMode = string.IsNullOrWhiteSpace(baseline.TelemetryServiceOriginalStartMode)
                ? "Auto"
                : baseline.TelemetryServiceOriginalStartMode;

            changed = true;
            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.Telemetry",
                    $"[DRY-RUN] Would restore service '{TelemetryServiceName}' startMode={targetStartMode}, state={baseline.TelemetryServiceOriginalState}.");
            }
            else
            {
                bool configured = await _services.SetServiceStartModeAsync(TelemetryServiceName, targetStartMode, cancellationToken).ConfigureAwait(false);
                bool started = true;
                if (string.Equals(baseline.TelemetryServiceOriginalState, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    started = await _services.StartServiceAsync(TelemetryServiceName, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                }

                if (configured && started)
                {
                    _logger.LogInfo("SafeTweaks.Telemetry", $"[OK] Restored service '{TelemetryServiceName}' ({targetStartMode}).");
                }
                else
                {
                    string err = $"Failed to restore service '{TelemetryServiceName}' (config={configured}, start={started}).";
                    failedOperations.Add(err);
                    _logger.LogWarning("SafeTweaks.Telemetry", err);
                }
            }
        }

        if (failedOperations.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", failedOperations));
        }

        return changed;
    }

    private static int? ReadInt(object? raw)
    {
        if (raw is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }
}
