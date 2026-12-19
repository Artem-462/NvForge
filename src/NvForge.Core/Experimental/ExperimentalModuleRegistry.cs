namespace NvForge.Core.Experimental;

public sealed class ExperimentalModuleRegistry
{
    public IReadOnlyList<IExperimentalModule> Modules { get; } =
    [
        new NvmlHealthProbeModule(),
        new PresentMonVerifierModule()
    ];

    public IReadOnlyList<IExperimentalModule> ActiveModules =>
        Modules.Where(m => m.IsImplemented).ToList();
}
