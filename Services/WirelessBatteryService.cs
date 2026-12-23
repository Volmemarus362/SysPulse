using System.Runtime.InteropServices;
using System.Text;

namespace SysPulse.Services;

/// <summary>Values used by <see cref="WirelessBatteryInfo.Status"/>.</summary>
public static class WirelessBatteryStatus
{
    /// <summary>Device answered and reports a charge level in <see cref="WirelessBatteryInfo.Percent"/>.</summary>
    public const string Ok = "OK";
    /// <summary>Razer dongle is present but the mouse reports raw level 0 (asleep / off).</summary>
    public const string Sleeping = "Sleeping";
    /// <summary>Recognized device did not reply to the telemetry query (asleep, off or unplugged).</summary>
    public const string NotResponding = "NotResponding";
    /// <summary>Device node was found but exposes no usable charge level.</summary>
    public const string NoLevel = "NoLevel";
    /// <summary>Recognized USB device has an unexpected HID report layout and was not queried.</summary>
    public const string Unsupported = "Unsupported";
    /// <summary>Unexpected error while querying the device.</summary>
    public const string Error = "Error";
}

/// <summary>
/// One wireless device candidate found by <see cref="WirelessBatteryService"/>.
/// Instances returned by <see cref="WirelessBatteryService.GetDevices"/> always have
/// <see cref="ReportsLevel"/> == true; diagnostics may also contain entries without a level.
/// </summary>
public sealed record WirelessBatteryInfo
{
    /// <summary>Stable identifier: HID interface path (Razer) or PnP device instance id (Bluetooth).</summary>
    public string DeviceId { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Battery level 0..100, or null when the device did not report one.</summary>
    public int? Percent { get; init; }
    /// <summary>Charging flag; null when the transport does not expose it (Bluetooth) or the query failed.</summary>
    public bool? IsCharging { get; init; }
    /// <summary>One of the <see cref="WirelessBatteryStatus"/> constants.</summary>
    public string Status { get; init; } = WirelessBatteryStatus.Ok;
    /// <summary>"Razer HID" or "Bluetooth".</summary>
    public string Transport { get; init; } = "";
    /// <summary>True when the device family is supported by this service (Razer Viper V3 Pro dongle, Bluetooth battery node).</summary>
    public bool IsSupported { get; init; } = true;
    /// <summary>True when <see cref="Percent"/> holds a level (0..100) actually reported by the device.</summary>
    public bool ReportsLevel => Percent is >= 0 and <= 100;
    /// <summary>Human-readable diagnostic detail (raw value, open mode, failure reason).</summary>
    public string? Detail { get; init; }
    /// <summary>Тип устройства только для отрисовки понятной иконки: keyboard, headphones или mouse.</summary>
    public string DeviceKind
    {
        get
        {
            string n = Name.ToLowerInvariant();
            if (n.Contains("keyboard") || n.Contains("keychron") || n.Contains("клавиат") || n.Contains(" kbd") || n.Contains("kbd ")) return "keyboard";
            if (n.Contains("head") || n.Contains("наушн") || n.Contains("headset") || n.Contains("buds") || n.Contains("airpods") || n.Contains("audio")) return "headphones";
            return "mouse";
        }
    }
}

/// <summary>
/// Read-only wireless-device battery discovery ported from BatteryTray:
///  * Razer Viper V3 Pro (<c>VID_1532&amp;PID_00C1</c>) via its 91-byte HID feature report
///    (command class 0x07, id 0x80 battery, id 0x84 charging), exactly as BatteryTray / OpenRazer do it.
///    This is read-only telemetry: the only outbound traffic is the standard HID feature command
///    (<c>HidD_SetFeature</c>) that asks for the battery; no firmware/OTA/vendor writes are ever sent.
///  * Bluetooth (BTHENUM / BTHLE) devices via the Windows PnP battery properties
///    <c>{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2</c> and <c>{49CD1F76-5626-4B17-A4E8-18B4AA1A2213} 10</c>.
/// No other vendors/PIDs are probed.
/// </summary>
/// <remarks>
/// Threading: <see cref="RefreshAsync"/> runs discovery on a worker thread (never blocks the caller's
/// thread with HID I/O), serializes refreshes with a semaphore and publishes immutable snapshots under
/// a lock. <see cref="GetDevices"/> / <see cref="GetDiagnostics"/> only read the cached snapshots and
/// may be called from any thread at any time. <see cref="Updated"/> is raised on a worker thread with
/// the new snapshot; UI callers must marshal it to their dispatcher.
/// </remarks>
public sealed class WirelessBatteryService : IDisposable
{
    /// <summary>Последний снимок для окон настроек/виджета; обновляется фоновым опросом приложения.</summary>
    public static volatile IReadOnlyList<WirelessBatteryInfo> LatestDevices = Array.Empty<WirelessBatteryInfo>();
    private const ushort RazerVendorId = 0x1532;
    private const ushort RazerViperV3ProProductId = 0x00C1;
    private const int RazerReportLength = 91;

    // Razer protocol constants (ported verbatim from BatteryTray).
    private const byte RazerClass = 0x07;
    private const byte RazerBatteryCommand = 0x80;
    private const byte RazerChargingCommand = 0x84;
    private const byte RazerFirstTransactionId = 0x1F;
    private static readonly byte[] RazerFallbackTransactionIds = { 0x3F, 0xFF, 0x08, 0x9F };

    // Bluetooth PnP battery properties: {104EA319-...} pid 2 first, then {49CD1F76-...} pid 10.
    private static readonly Guid[] BtBatteryPropertyFormats =
    {
        new("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
        new("49CD1F76-5626-4B17-A4E8-18B4AA1A2213"),
    };
    private static readonly uint[] BtBatteryPropertyIds = { 2, 10 };

    private readonly object _sync = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private IReadOnlyList<WirelessBatteryInfo> _devices = Array.Empty<WirelessBatteryInfo>();
    private IReadOnlyList<WirelessBatteryInfo> _diagnostics = Array.Empty<WirelessBatteryInfo>();
    private DateTime _lastRefreshUtc;
    private string? _lastError;
    private volatile bool _disposed;

    /// <summary>
    /// Raised after a successful refresh (on the worker thread that completed the discovery) with the
    /// new device snapshot (only devices that report a charge level). Callers must marshal to their UI.
    /// </summary>
    public event Action<IReadOnlyList<WirelessBatteryInfo>>? Updated;

    /// <summary>UTC time of the last completed refresh; <see cref="DateTime.MinValue"/> before the first one.</summary>
    public DateTime LastRefreshUtc
    {
        get { lock (_sync) return _lastRefreshUtc; }
    }

    /// <summary>Error text of the last refresh that failed unexpectedly; null after a successful refresh.</summary>
    public string? LastError
    {
        get { lock (_sync) return _lastError; }
    }

    /// <summary>
    /// Cached result of the last refresh: ONLY devices that actually report a charge level
    /// (<see cref="WirelessBatteryInfo.ReportsLevel"/>). Empty before the first successful refresh.
    /// Safe to call from any thread; never performs I/O.
    /// </summary>
    public IReadOnlyList<WirelessBatteryInfo> GetDevices()
    {
        lock (_sync) return _devices;
    }

    /// <summary>
    /// Cached diagnostics from the last refresh: every candidate examined (including recognized devices
    /// that are asleep / did not answer and Bluetooth nodes without a usable level), with Status/Detail.
    /// A superset of <see cref="GetDevices"/>; do not show entries without <see cref="WirelessBatteryInfo.ReportsLevel"/> in the UI.
    /// </summary>
    public IReadOnlyList<WirelessBatteryInfo> GetDiagnostics()
    {
        lock (_sync) return _diagnostics;
    }

    /// <summary>
    /// Runs discovery on a worker thread, caches the result and returns the devices that report a charge
    /// level. Safe to call periodically; concurrent calls are serialized. Cancellation is honored between
    /// device queries. Unexpected discovery errors are captured in <see cref="LastError"/> and the previous
    /// cache is returned, so periodic callers never crash.
    /// </summary>
    public async Task<IReadOnlyList<WirelessBatteryInfo>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            (List<WirelessBatteryInfo> Supported, List<WirelessBatteryInfo> Diagnostics) collected;
            try
            {
                collected = await Task.Run(() => Collect(cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_sync) _lastError = ex.GetType().Name + ": " + ex.Message;
                return GetDevices();
            }

            IReadOnlyList<WirelessBatteryInfo> devices = Array.AsReadOnly(collected.Supported.ToArray());
            IReadOnlyList<WirelessBatteryInfo> diagnostics = Array.AsReadOnly(collected.Diagnostics.ToArray());

            lock (_sync)
            {
                _devices = devices;
                _diagnostics = diagnostics;
                LatestDevices = devices;
                _lastRefreshUtc = DateTime.UtcNow;
                _lastError = null;
            }

            Updated?.Invoke(devices);
            return devices;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>Stops future refreshes. No native handles are held between refreshes, so nothing else is required.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }

    // ---------------------------------------------------------------------------------------------
    // Discovery orchestration
    // ---------------------------------------------------------------------------------------------

    private static (List<WirelessBatteryInfo> Supported, List<WirelessBatteryInfo> Diagnostics) Collect(CancellationToken ct)
    {
        var supported = new List<WirelessBatteryInfo>();
        var diagnostics = new List<WirelessBatteryInfo>();

        try
        {
            CollectRazer(supported, diagnostics, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            diagnostics.Add(new WirelessBatteryInfo
            {
                DeviceId = "razer:1532:00C1",
                Name = "Razer",
                Transport = "Razer HID",
                IsSupported = false,
                Status = WirelessBatteryStatus.Error,
                Detail = ex.GetType().Name + ": " + ex.Message,
            });
        }

        try
        {
            CollectBluetooth(supported, diagnostics, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            diagnostics.Add(new WirelessBatteryInfo
            {
                DeviceId = "bluetooth",
                Name = "Bluetooth",
                Transport = "Bluetooth",
                IsSupported = false,
                Status = WirelessBatteryStatus.Error,
                Detail = ex.GetType().Name + ": " + ex.Message,
            });
        }

        return (supported, diagnostics);
    }

    // ---------------------------------------------------------------------------------------------
    // Razer Viper V3 Pro over HID feature reports
    // ---------------------------------------------------------------------------------------------

    private static void CollectRazer(List<WirelessBatteryInfo> supported, List<WirelessBatteryInfo> diagnostics, CancellationToken ct)
    {
        // Only VID_1532&PID_00C1 (Razer Viper V3 Pro receiver) is enumerated; everything else is ignored.
        List<HidNative.HidInterface> interfaces = HidNative.FindInterfaces(RazerVendorId, RazerViperV3ProProductId);
        if (interfaces.Count == 0) return;

        HidNative.HidInterface? target = null;
        foreach (HidNative.HidInterface hi in interfaces)
        {
            if (hi.FeatureReportByteLength == RazerReportLength)
            {
                target = hi;
                break;
            }
        }

        if (target is null)
        {
            string lengths = string.Join("/", interfaces.Select(i => i.FeatureReportByteLength.ToString()));
            diagnostics.Add(new WirelessBatteryInfo
            {
                DeviceId = interfaces[0].Path,
                Name = string.IsNullOrWhiteSpace(interfaces[0].Product) ? "Razer" : interfaces[0].Product!.Trim(),
                Transport = "Razer HID",
                IsSupported = false,
                Status = WirelessBatteryStatus.Unsupported,
                Detail = "feature report length " + lengths + " (expected 91)",
            });
            return;
        }

        WirelessBatteryInfo info = ReadRazerDevice(target, ct);
        diagnostics.Add(info);
        if (info.ReportsLevel) supported.Add(info);
    }

    private static WirelessBatteryInfo ReadRazerDevice(HidNative.HidInterface hi, CancellationToken ct)
    {
        string name = string.IsNullOrWhiteSpace(hi.Product) ? "Razer" : hi.Product!.Trim();
        var info = new WirelessBatteryInfo
        {
            DeviceId = hi.Path,
            Name = name,
            Transport = "Razer HID",
            IsSupported = true,
            Status = WirelessBatteryStatus.NotResponding,
        };

        // Zero-access open is enough to identify the device (already done during enumeration).
        // Feature commands need a read/write handle; fall back like BatteryTray did.
        if (!HidNative.OpenForIo(hi.Path, out IntPtr handle, out string mode))
        {
            return info with { Status = WirelessBatteryStatus.Error, Detail = "HID open failed (" + mode + ")" };
        }

        try
        {
            byte tid = RazerFirstTransactionId;
            if (!RazerQueryWithFallback(handle, ref tid, RazerClass, RazerBatteryCommand, out byte[]? args, out byte batteryStatus, ct) || args is null)
            {
                return info with { Detail = "no reply to battery query (status 0x" + batteryStatus.ToString("X2") + ", open " + mode + ")" };
            }

            int raw = args[1];
            if (raw == 0)
            {
                // BatteryTray treats raw 0 as "mouse is asleep" rather than 0 %.
                return info with { Status = WirelessBatteryStatus.Sleeping, Detail = "raw level 0 (mouse asleep or off), open " + mode };
            }

            int percent = Math.Clamp((raw * 100 + 127) / 255, 0, 100);
            WirelessBatteryInfo result = info with
            {
                Percent = percent,
                Status = WirelessBatteryStatus.Ok,
                Detail = "raw=" + raw + ", open=" + mode,
            };

            // Charging: class 0x07, id 0x84, args[1] == 1. Use the next transaction id, with the
            // BatteryTray-proven id as a fallback. A failure here only leaves IsCharging null.
            byte chargingTid = unchecked((byte)(tid + 1));
            bool chargingOk = RazerCommand(handle, chargingTid, RazerClass, RazerChargingCommand, out byte[]? chArgs, out _, ct);
            if ((!chargingOk || chArgs is null) && chargingTid != tid)
                chargingOk = RazerCommand(handle, tid, RazerClass, RazerChargingCommand, out chArgs, out _, ct);
            if (chargingOk && chArgs is not null)
                result = result with { IsCharging = chArgs[1] == 1 };

            return result;
        }
        finally
        {
            HidNative.Close(handle);
        }
    }

    /// <summary>
    /// Sends the query with <paramref name="tid"/>; on failure retries the transaction ids BatteryTray
    /// used (0x3F, 0xFF, 0x08, 0x9F). <paramref name="tid"/> is updated to the id that succeeded.
    /// </summary>
    private static bool RazerQueryWithFallback(IntPtr handle, ref byte tid, byte cls, byte id, out byte[]? args, out byte status, CancellationToken ct)
    {
        byte used = tid;
        if (RazerCommand(handle, used, cls, id, out args, out status, ct))
        {
            tid = used;
            return true;
        }

        foreach (byte fallback in RazerFallbackTransactionIds)
        {
            if (fallback == used) continue;
            if (RazerCommand(handle, fallback, cls, id, out args, out status, ct))
            {
                tid = fallback;
                return true;
            }
        }

        args = null;
        return false;
    }

    /// <summary>
    /// 91-byte Razer feature report (1 report-id byte + 90-byte razer_report), ported verbatim from
    /// BatteryTray's <c>Providers.RazerCommand</c> (OpenRazer / BatteryHub layout):
    ///   buffer[0]      report id (0)
    ///   buffer[1]      status
    ///   buffer[2]      transaction id
    ///   buffer[3..4]   remaining packets
    ///   buffer[5]      protocol type (0 = request, response carries 0x02)
    ///   buffer[6]      data size (2)
    ///   buffer[7]      command class
    ///   buffer[8]      command id
    ///   buffer[9..88]  arguments (80 bytes; args[i] == buffer[9 + i])
    ///   buffer[89]     CRC = XOR of buffer[3..88] (struct bytes 2..87)
    ///   buffer[90]     reserved
    /// Only the standard Get/SetFeature telemetry exchange is performed; nothing else is written.
    /// </summary>
    private static bool RazerCommand(IntPtr handle, byte tid, byte cls, byte id, out byte[]? args, out byte status, CancellationToken ct)
    {
        args = null;
        status = 0;

        byte[] request = new byte[RazerReportLength];
        request[0] = 0x00; // report id
        request[1] = 0x00; // status
        request[2] = tid;
        request[5] = 0x00; // protocol type
        request[6] = 0x02; // data size
        request[7] = cls;
        request[8] = id;

        byte crc = 0;
        for (int i = 3; i <= 88; i++) crc ^= request[i];
        request[89] = crc;
        request[90] = 0x00;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!HidNative.SetFeature(handle, request, RazerReportLength)) return false;
            Thread.Sleep(attempt == 0 ? 15 : 40);

            byte[] response = new byte[RazerReportLength];
            response[0] = 0x00;
            if (!HidNative.GetFeature(handle, response, RazerReportLength)) return false;

            byte[] payload = new byte[90];
            Array.Copy(response, 1, payload, 0, 90);

            byte rcrc = 0;
            for (int i = 2; i < 88; i++) rcrc ^= payload[i];
            if (payload[88] != rcrc) continue;
            if (payload[1] != tid || payload[5] != 0x02 || payload[6] != cls || payload[7] != id) continue;

            status = payload[0];
            if (status == 0x02)
            {
                args = new byte[80];
                Array.Copy(payload, 8, args, 0, 80);
                return true;
            }
            if (status == 0x01)
            {
                Thread.Sleep(30);
                continue;
            }
            return false;
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Bluetooth / BLE devices via PnP battery properties
    // ---------------------------------------------------------------------------------------------

    private static void CollectBluetooth(List<WirelessBatteryInfo> supported, List<WirelessBatteryInfo> diagnostics, CancellationToken ct)
    {
        IntPtr set = PnP.SetupDiGetClassDevs(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, PnP.DIGCF_PRESENT | PnP.DIGCF_ALLCLASSES);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return;

        try
        {
            var did = new PnP.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<PnP.SP_DEVINFO_DATA>() };

            for (uint index = 0; ; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (!PnP.SetupDiEnumDeviceInfo(set, index, ref did)) break;

                var idBuf = new StringBuilder(512);
                if (!PnP.SetupDiGetDeviceInstanceId(set, ref did, idBuf, (uint)idBuf.Capacity, out _)) continue;

                string instanceId = idBuf.ToString();
                if (!instanceId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) &&
                    !instanceId.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase))
                    continue;

                int level = -1;
                bool sawBatteryProperty = false;

                for (int k = 0; k < BtBatteryPropertyFormats.Length; k++)
                {
                    if (!PnP.TryGetDevicePropertyInt(set, ref did, BtBatteryPropertyFormats[k], BtBatteryPropertyIds[k], out int value))
                        continue;

                    sawBatteryProperty = true;
                    // Only 1..100 is accepted as a real charge level; 0 / out-of-range fall through to the next property.
                    if (value >= 1 && value <= 100)
                    {
                        level = value;
                        break;
                    }
                }

                string name = GetBluetoothName(set, ref did, instanceId);
                bool hasLevel = level >= 1;

                var info = new WirelessBatteryInfo
                {
                    DeviceId = instanceId,
                    Name = name,
                    Transport = "Bluetooth",
                    IsSupported = sawBatteryProperty,
                    Percent = hasLevel ? level : null,
                    // Windows does not expose a dependable charging flag for BTHENUM/BTHLE battery nodes.
                    IsCharging = null,
                    Status = hasLevel ? WirelessBatteryStatus.Ok : WirelessBatteryStatus.NoLevel,
                    Detail = hasLevel
                        ? "PnP battery property"
                        : sawBatteryProperty
                            ? "PnP battery property present but not in 1..100"
                            : "no PnP battery property",
                };

                diagnostics.Add(info);
                if (info.ReportsLevel) supported.Add(info);
            }
        }
        finally
        {
            PnP.SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static string GetBluetoothName(IntPtr set, ref PnP.SP_DEVINFO_DATA did, string instanceId)
    {
        // SPDRP_FRIENDLYNAME (0x0C), then SPDRP_DEVICEDESC (0x00), then the instance-id tail.
        foreach (uint property in new uint[] { 0x0C, 0x00 })
        {
            if (PnP.TryGetDeviceRegistryString(set, ref did, property, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value!.Trim();
        }

        int idx = instanceId.LastIndexOf('\\');
        return idx >= 0 ? instanceId.Substring(idx + 1) : instanceId;
    }

    // ---------------------------------------------------------------------------------------------
    // Native HID / SetupAPI interop
    // ---------------------------------------------------------------------------------------------

    private static class HidNative
    {
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1;
        private const uint FILE_SHARE_WRITE = 2;
        private const uint OPEN_EXISTING = 3;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES
        {
            public int Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        public sealed class HidInterface
        {
            public string Path = "";
            public ushort VendorId;
            public ushort ProductId;
            public string? Product;
            /// <summary>Feature report byte length from HIDP_CAPS; 0 when caps could not be read.</summary>
            public int FeatureReportByteLength;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetPreparsedData(IntPtr hDevice, out IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern int HidP_GetCaps(IntPtr preparsedData, ref HIDP_CAPS capabilities);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(IntPtr hDevice, ref HIDD_ATTRIBUTES attributes);

        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool HidD_GetProductString(IntPtr hDevice, StringBuilder buffer, int bufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetFeature(IntPtr hDevice, [Out] byte[] reportBuffer, int reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_SetFeature(IntPtr hDevice, [In] byte[] reportBuffer, int reportBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// Enumerates present HID interfaces of one vendor/product only. Every interface is opened with
        /// zero access just to read its attributes/product string/caps; no writes and no feature
        /// commands happen here, and non-matching devices are never opened for I/O.
        /// </summary>
        public static List<HidInterface> FindInterfaces(ushort vendorId, ushort productId)
        {
            var result = new List<HidInterface>();
            Guid hidGuid = new("4d1e55b2-f16f-11cf-88cb-001111000030");
            IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == InvalidHandleValue) return result;

            try
            {
                var did = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };

                for (uint index = 0; ; index++)
                {
                    if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, index, ref did)) break;

                    IntPtr detail = Marshal.AllocHGlobal(2048);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref did, detail, 2048, out _, IntPtr.Zero)) continue;

                        string? path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        if (string.IsNullOrEmpty(path)) continue;

                        if (!OpenZeroAccess(path, out IntPtr handle)) continue;
                        try
                        {
                            var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                            if (!HidD_GetAttributes(handle, ref attrs)) continue;
                            if (attrs.VendorID != vendorId || attrs.ProductID != productId) continue;

                            var hi = new HidInterface
                            {
                                Path = path,
                                VendorId = attrs.VendorID,
                                ProductId = attrs.ProductID,
                            };

                            var sb = new StringBuilder(256);
                            if (HidD_GetProductString(handle, sb, sb.Capacity)) hi.Product = sb.ToString();

                            if (HidD_GetPreparsedData(handle, out IntPtr preparsed))
                            {
                                try
                                {
                                    var caps = new HIDP_CAPS { Reserved = new ushort[17] };
                                    if (HidP_GetCaps(preparsed, ref caps) == 0x00110000)
                                        hi.FeatureReportByteLength = caps.FeatureReportByteLength;
                                }
                                finally
                                {
                                    HidD_FreePreparsedData(preparsed);
                                }
                            }

                            result.Add(hi);
                        }
                        finally
                        {
                            CloseHandle(handle);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detail);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfo);
            }

            return result;
        }

        private static bool OpenZeroAccess(string path, out IntPtr handle)
        {
            handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            return handle != InvalidHandleValue;
        }

        /// <summary>
        /// Opens the device for feature I/O: read/write first, then read-only, then zero-access
        /// (identical fallback chain to BatteryTray's <c>HidNative.Open</c>).
        /// </summary>
        public static bool OpenForIo(string path, out IntPtr handle, out string mode)
        {
            IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h != InvalidHandleValue) { handle = h; mode = "rw"; return true; }

            h = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h != InvalidHandleValue) { handle = h; mode = "r"; return true; }

            h = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h != InvalidHandleValue) { handle = h; mode = "0"; return true; }

            handle = InvalidHandleValue;
            mode = "err" + Marshal.GetLastWin32Error();
            return false;
        }

        public static void Close(IntPtr handle)
        {
            if (handle != InvalidHandleValue) CloseHandle(handle);
        }

        public static bool SetFeature(IntPtr handle, byte[] buffer, int length)
        {
            return HidD_SetFeature(handle, buffer, length);
        }

        public static bool GetFeature(IntPtr handle, byte[] buffer, int length)
        {
            return HidD_GetFeature(handle, buffer, length);
        }
    }

    private static class PnP
    {
        public const uint DIGCF_PRESENT = 0x02;
        public const uint DIGCF_ALLCLASSES = 0x04;

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property, out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDevicePropertyW", SetLastError = true)]
        private static extern bool SetupDiGetDeviceProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref DEVPROPKEY propertyKey, out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        /// <summary>
        /// Reads an integer device property using the same type handling as BatteryTray:
        /// DEVPROP_TYPE_BYTE (3) / UINT16 (5) / UINT32 (7). Returns false when the property is
        /// missing, has another type or the buffer is too small.
        /// </summary>
        public static bool TryGetDevicePropertyInt(IntPtr set, ref SP_DEVINFO_DATA did, Guid fmtid, uint pid, out int value)
        {
            value = 0;
            var key = new DEVPROPKEY { fmtid = fmtid, pid = pid };
            byte[] buffer = new byte[16];
            if (!SetupDiGetDeviceProperty(set, ref did, ref key, out uint type, buffer, (uint)buffer.Length, out uint needed, 0))
                return false;

            if (type == 3 && needed >= 1) { value = buffer[0]; return true; }
            if (type == 5 && needed >= 2) { value = BitConverter.ToUInt16(buffer, 0); return true; }
            if (type == 7 && needed >= 4) { value = (int)BitConverter.ToUInt32(buffer, 0); return true; }
            return false;
        }

        public static bool TryGetDeviceRegistryString(IntPtr set, ref SP_DEVINFO_DATA did, uint property, out string? value)
        {
            value = null;
            byte[] buffer = new byte[1024];
            if (!SetupDiGetDeviceRegistryProperty(set, ref did, property, out _, buffer, (uint)buffer.Length, out uint needed))
                return false;
            if (needed <= 2) return false;

            int length = (int)Math.Min(needed, (uint)buffer.Length);
            string s = Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0');
            if (s.Length == 0) return false;
            value = s;
            return true;
        }
    }
}
