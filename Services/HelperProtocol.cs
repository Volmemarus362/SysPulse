namespace SysPulse.Services;

/// <summary>Одно показание повышенного помощника датчиков (JSON-строка в named pipe).</summary>
public sealed class SensorPayload
{
    public double? CpuTempC { get; set; }
    public string CpuTempSource { get; set; } = "";
    public double? BoardTempC { get; set; }
    public string BoardTempSource { get; set; } = "";
    /// <summary>Горячая точка GPU из LHM (NVML этого датчика не отдаёт); null — датчик не поддерживается.</summary>
    public double? GpuHotspotC { get; set; }
    /// <summary>Автоопределённые компоненты: CPU, плата, SuperIO, GPU, накопители.</summary>
    public List<string> HardwareInventory { get; set; } = new();
    public List<HelperDiskTemp> Disks { get; set; } = new();
    public bool FpsAvailable { get; set; }
    public double? Fps { get; set; }
    public string FpsApp { get; set; } = "";
    /// <summary>Полный путь к exe активного приложения — нужен основному процессу для значка.</summary>
    public string FpsAppPath { get; set; } = "";
    public string FpsError { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class HelperDiskTemp
{
    public string Name { get; set; } = "";
    public double? TempC { get; set; }
}

public static class HelperProtocol
{
    public const string PipeName = "SysPulse.Sensors.Helper.v1";
    public const string HelperArgument = "--helper";
}
