namespace NvForge.Core.Experimental;

public sealed class ExperimentalModuleRegistry
{
    public IReadOnlyList<IExperimentalModule> Modules { get; } =
    [
        new NvmlHealthProbeModule()
    ];

    public IReadOnlyList<IExperimentalModule> ActiveModules =>
        Modules.Where(m => m.IsImplemented).ToList();
}
