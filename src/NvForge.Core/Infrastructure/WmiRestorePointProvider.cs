using System.Globalization;
using System.Management;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Creates Windows System Restore Points via WMI root\default SystemRestore.
/// </summary>
public sealed class WmiRestorePointProvider : IRestorePointProvider
{
    private const uint RestorePointTypeModifySettings = 12;
    private const uint EventTypeBeginSystemChange = 100;

    public Task<RestorePointResult> CreateRestorePointAsync(
        string description,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CreateInternal(description, cancellationToken), cancellationToken);
    }

    private static RestorePointResult CreateInternal(string description, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string safeDescription = string.IsNullOrWhiteSpace(description)
            ? "NvForge Pre-Purge Restore Point"
            : description.Trim();

        try
        {
            var scope = new ManagementScope(@"\\.\root\default");
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            scope.Connect();

            using var restoreClass = new ManagementClass(scope, new ManagementPath("SystemRestore"), null);
            using ManagementBaseObject inParams = restoreClass.GetMethodParameters("CreateRestorePoint");
            inParams["Description"] = safeDescription;
            inParams["RestorePointType"] = RestorePointTypeModifySettings;
            inParams["EventType"] = EventTypeBeginSystemChange;

            using ManagementBaseObject outParams = restoreClass.InvokeMethod("CreateRestorePoint", inParams, null);
            int returnCode = Convert.ToInt32(outParams["ReturnValue"], CultureInfo.InvariantCulture);

            return returnCode == 0
                ? new RestorePointResult(true, "Windows System Restore Point created successfully.", returnCode)
                : new RestorePointResult(false, $"SystemRestore.CreateRestorePoint returned exit code {returnCode}.", returnCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new RestorePointResult(false, $"Administrator privileges required to create a restore point: {ex.Message}");
        }
        catch (ManagementException ex)
        {
            return new RestorePointResult(false, $"System Restore unavailable or disabled (WMI: {ex.Message}).");
        }
        catch (Exception ex)
        {
            return new RestorePointResult(false, $"Failed to create System Restore Point: {ex.Message}");
        }
    }
}
