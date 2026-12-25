using System.Runtime.InteropServices;

namespace PulseEye.Services;

public sealed class MemorySensor
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public double TotalGb { get; private set; }
    public double UsedGb { get; private set; }
    public double LoadPercent { get; private set; }

    public bool Sample()
    {
        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref mem)) return false;
        const double gb = 1024.0 * 1024.0 * 1024.0;
        TotalGb = mem.TotalPhys / gb;
        UsedGb = (mem.TotalPhys - mem.AvailPhys) / gb;
        LoadPercent = mem.TotalPhys > 0 ? Fmt.Clamp((mem.TotalPhys - mem.AvailPhys) * 100.0 / mem.TotalPhys, 0, 100) : 0;
        return true;
    }
}
