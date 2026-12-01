namespace CyberTelemetry.Models;

public sealed record CpuCoreDescriptor(
    int LogicalIndex,
    int PhysicalCoreIndex,
    bool IsPerformanceCore,
    string Label);
