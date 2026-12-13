namespace NvForge.Core.Experimental;

public interface IExperimentalModule
{
    string Id { get; }
    string TitleKey { get; }
    string DescriptionKey { get; }
    bool IsReadOnly { get; }
    bool IsImplemented { get; }
}

public sealed class NvmlHealthProbeModule : IExperimentalModule
{
    public string Id => "nvml-health-probe";
    public string TitleKey => "Lab_Probe_Title";
    public string DescriptionKey => "Lab_Probe_Subtitle";
    public bool IsReadOnly => true;
    public bool IsImplemented => true;
}
