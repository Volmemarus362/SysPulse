using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PulseEye.Services;

/// <summary>Values used by <see cref="WirelessBatteryInfo.Status"/>.</summary>
public static class WirelessBatteryStatus
{
    public const string Ok = "OK";
    public const string Sleeping = "Sleeping";
    public const string NotResponding = "NotResponding";
    public const string NoLevel = "NoLevel";
    public const string Unsupported = "Unsupported";
    public const string Error = "Error";
}

/// <summary>
/// One wireless device candidate found by <see cref="WirelessBatteryService"/>.
/// Instances returned by <see cref="WirelessBatteryService.GetDevices"/> always have
/// <see cref="ReportsLevel"/> == true; diagnostics may also contain entries without a level.
/// </summary>
public sealed record WirelessBatteryInfo
{
    public string DeviceId { get; init; } = "";
    public string Name { get; init; } = "";
    public int? Percent { get; init; }
    public bool? IsCharging { get; init; }
    public string Status { get; init; } = WirelessBatteryStatus.Ok;
    /// <summary>"Razer HID", "Logitech HID++", "SteelSeries HID", "Corsair HID", "Sony HID", "Xbox XInput", or "Bluetooth".</summary>
    public string Transport { get; init; } = "";
    public bool IsSupported { get; init; } = true;
    public bool ReportsLevel => Percent is >= 0 and <= 100;
    public string? Detail { get; init; }
    /// <summary>Узел PnP самого устройства: общий для всех его HID-интерфейсов, у Bluetooth содержит адрес.</summary>
    internal string? PhysicalId { get; init; }

    /// <summary>Тип устройства для отрисовки иконки: keyboard, headphones, gamepad или mouse.</summary>
    public string DeviceKind => ClassifyDeviceKind(Name, Transport);

    public static string ClassifyDeviceKind(string? name, string? transport = null)
    {
        string n = (name ?? "").ToLowerInvariant();
        string t = (transport ?? "").ToLowerInvariant();
        if (t.Contains("xbox") || t.Contains("sony") ||
            n.Contains("xbox") || n.Contains("dualsense") || n.Contains("dualshock") ||
            n.Contains("controller") || n.Contains("gamepad") || n.Contains("геймпад") ||
            n.Contains("8bitdo") || n.Contains("switch pro"))
            return "gamepad";
        if (n.Contains("keyboard") || n.Contains("keychron") || n.Contains("клавиат") ||
            n.Contains(" kbd") || n.Contains("kbd ") || n.Contains("blackwidow") ||
            n.Contains("deathstalker") || n.Contains("g915") || n.Contains("mx keys") ||
            n.Contains("apex pro") || n.Contains("k57") || n.Contains("joro"))
            return "keyboard";
        if (n.Contains("head") || n.Contains("наушн") || n.Contains("headset") ||
            n.Contains("buds") || n.Contains("airpods") || n.Contains("audio") ||
            n.Contains("arctis") || n.Contains("barracuda") || n.Contains("blackshark") ||
            n.Contains("virtuoso") || n.Contains("hs70") || n.Contains("hs80") ||
            n.Contains("g pro x 2") || n.Contains("g733") || n.Contains("g535") ||
            n.Contains("cloud "))
            return "headphones";
        return "mouse";
    }
}

/// <summary>
/// Мультивендорный read-only опрос батарей беспроводной периферии (замена G HUB / Synapse / iCUE / GG):
///  * Razer HID (VID_1532) — беспроводные мыши, клавиатуры и HyperPolling донглы (91-байт feature report);
///  * Logitech HID++ 2.0 (VID_046D) — Unifying, Logi Bolt, Lightspeed донглы и прямые беспроводные устройства (фичи 0x1004 / 0x1000 / 0x1001);
///  * SteelSeries HID (VID_1038) — Aerox / Prime / Rival 3 Wireless, Arctis 7 / 7+ / 9 / Nova 7 / Nova Pro Wireless;
///  * Corsair HID (VID_1B1C) — Slipstream / Dark Core / Harpoon / Ironclaw / Katar / HS80 / Virtuoso;
///  * Sony DualSense / DualSense Edge / DualShock 4 (VID_054C) — чтение байта батареи из HID input report;
///  * Xbox Wireless Controller — нативный XInputGetBatteryInformation (xinput1_4.dll);
///  * Bluetooth / BLE (BTHENUM / BTHLE) — стандартные Windows PnP battery properties.
/// Все запросы строго read-only (только чтение телеметрии батареи) и отправляются только устройствам из таблиц ниже.
/// Каждое устройство опрашивается на своём потоке с ограничением по времени (<see cref="DeviceGuard"/>).
/// </summary>
public sealed class WirelessBatteryService : IDisposable
{
    public static volatile IReadOnlyList<WirelessBatteryInfo> LatestDevices = Array.Empty<WirelessBatteryInfo>();
    private static long _latestRefreshTicks;
    /// <summary>Время последнего завершённого опроса (UTC); <see cref="DateTime.MinValue"/> — опроса ещё не было.</summary>
    public static DateTime LatestRefreshUtc => new(Interlocked.Read(ref _latestRefreshTicks), DateTimeKind.Utc);

    private const ushort RazerVendorId = 0x1532;
    private const ushort LogitechVendorId = 0x046D;
    private const ushort SteelSeriesVendorId = 0x1038;
    private const ushort CorsairVendorId = 0x1B1C;
    private const ushort SonyVendorId = 0x054C;
    private const ushort AttackSharkVendorId = AttackSharkProtocol.VendorId;

    private const string RazerTransport = "Razer HID";
    private const string LogitechTransport = "Logitech HID++";
    private const string SteelSeriesTransport = "SteelSeries HID";
    private const string CorsairTransport = "Corsair HID";
    private const string SonyTransport = "Sony HID";
    private const string AttackSharkTransport = AttackSharkProtocol.Transport;
    private const string XboxTransport = "Xbox XInput";
    private const string BluetoothTransport = "Bluetooth";

    private const int RazerReportLength = 91;
    private const byte RazerClass = 0x07;
    private const byte RazerBatteryCommand = 0x80;
    private const byte RazerChargingCommand = 0x84;
    private static readonly byte[] RazerFallbackTransactionIds = { 0x1F, 0x3F, 0xFF, 0x08, 0x9F };

    /// <summary>TransactionId и WaitMs (пауза до чтения ответа) у моделей разные; батареечные модели не сообщают о зарядке.</summary>
    internal readonly record struct RazerSpec(string Name, byte TransactionId, int WaitMs = 31, bool ReportsCharging = true);

    // Таблицы заполняются через Add: повтор PID — исключение, а не молча затёртая запись.
    // Источник: OpenRazer driver/razermouse_driver.{h,c}, driver/razerkbd_driver.{h,c} (razer_attr_read_charge_level).
    internal static readonly Dictionary<ushort, RazerSpec> RazerDevices = new()
    {
        { 0x0059, new("Razer Lancehead (Wired)", 0x3F) },
        { 0x005A, new("Razer Lancehead", 0x3F) },
        { 0x0062, new("Razer Atheris", 0x1F, 400, ReportsCharging: false) },
        { 0x006F, new("Razer Lancehead", 0x1F) },
        { 0x0070, new("Razer Lancehead (Wired)", 0x1F) },
        { 0x0072, new("Razer Mamba", 0x3F) },
        { 0x0073, new("Razer Mamba (Wired)", 0x3F) },
        { 0x0077, new("Razer Pro Click", 0x1F) },
        { 0x007A, new("Razer Viper Ultimate (Wired)", 0xFF, 60) },
        { 0x007B, new("Razer Viper Ultimate", 0xFF, 60) },
        { 0x007C, new("Razer DeathAdder V2 Pro (Wired)", 0x3F, 60) },
        { 0x007D, new("Razer DeathAdder V2 Pro", 0x3F, 60) },
        { 0x0080, new("Razer Pro Click (Wired)", 0x1F) },
        { 0x0083, new("Razer Basilisk X HyperSpeed", 0xFF, ReportsCharging: false) },
        { 0x0086, new("Razer Basilisk Ultimate (Wired)", 0x1F) },
        { 0x0088, new("Razer Basilisk Ultimate", 0x1F) },
        { 0x008F, new("Razer Naga Pro (Wired)", 0x1F) },
        { 0x0090, new("Razer Naga Pro", 0x1F) },
        { 0x0094, new("Razer Orochi V2", 0x1F, 400, ReportsCharging: false) },
        { 0x0095, new("Razer Orochi V2 Bluetooth", 0x1F, 400, ReportsCharging: false) },
        { 0x009A, new("Razer Pro Click Mini", 0x1F) },
        { 0x009C, new("Razer DeathAdder V2 X HyperSpeed", 0x1F, ReportsCharging: false) },
        { 0x009E, new("Razer Viper Mini Signature Edition (Wired)", 0x1F, 60) },
        { 0x009F, new("Razer Viper Mini Signature Edition", 0x1F, 60) },
        { 0x00A5, new("Razer Viper V2 Pro (Wired)", 0x1F) },
        { 0x00A6, new("Razer Viper V2 Pro", 0x1F) },
        { 0x00A7, new("Razer Naga V2 Pro (Wired)", 0x1F) },
        { 0x00A8, new("Razer Naga V2 Pro", 0x1F) },
        { 0x00AA, new("Razer Basilisk V3 Pro (Wired)", 0x1F) },
        { 0x00AB, new("Razer Basilisk V3 Pro", 0x1F) },
        { 0x00AF, new("Razer Cobra Pro (Wired)", 0x1F) },
        { 0x00B0, new("Razer Cobra Pro", 0x1F) },
        { 0x00B3, new("Razer HyperPolling Wireless Dongle", 0x1F, 60) },
        { 0x00B4, new("Razer Naga V2 HyperSpeed", 0x1F, ReportsCharging: false) },
        { 0x00B6, new("Razer DeathAdder V3 Pro (Wired)", 0x1F) },
        { 0x00B7, new("Razer DeathAdder V3 Pro", 0x1F) },
        { 0x00B8, new("Razer Viper V3 HyperSpeed", 0x1F, 60, ReportsCharging: false) },
        { 0x00B9, new("Razer Basilisk V3 X HyperSpeed", 0x1F, ReportsCharging: false) },
        { 0x00BE, new("Razer DeathAdder V4 Pro (Wired)", 0x1F) },
        { 0x00BF, new("Razer DeathAdder V4 Pro", 0x1F) },
        { 0x00C0, new("Razer Viper V3 Pro (Wired)", 0x1F) },
        { 0x00C1, new("Razer Viper V3 Pro", 0x1F, 60) },
        { 0x00C2, new("Razer DeathAdder V3 Pro (Wired)", 0x1F) },
        { 0x00C3, new("Razer DeathAdder V3 Pro", 0x1F) },
        { 0x00C4, new("Razer DeathAdder V3 HyperSpeed (Wired)", 0x1F) },
        { 0x00C5, new("Razer DeathAdder V3 HyperSpeed", 0x1F) },
        { 0x00C7, new("Razer Pro Click V2 Vertical Edition (Wired)", 0x1F) },
        { 0x00C8, new("Razer Pro Click V2 Vertical Edition", 0x1F) },
        { 0x00CC, new("Razer Basilisk V3 Pro 35K (Wired)", 0x1F) },
        { 0x00CD, new("Razer Basilisk V3 Pro 35K", 0x1F) },
        { 0x00D0, new("Razer Pro Click V2 (Wired)", 0x1F) },
        { 0x00D1, new("Razer Pro Click V2", 0x1F) },
        { 0x00D3, new("Razer Basilisk Mobile (Wired)", 0x1F, ReportsCharging: false) },
        { 0x00D4, new("Razer Basilisk Mobile", 0x1F, ReportsCharging: false) },
        { 0x00D6, new("Razer Basilisk V3 Pro 35K Phantom Green Edition (Wired)", 0x1F) },
        { 0x00D7, new("Razer Basilisk V3 Pro 35K Phantom Green Edition", 0x1F) },
        { 0x00DA, new("Razer Cobra HyperSpeed (Wired)", 0x1F) },
        { 0x00DB, new("Razer Cobra HyperSpeed", 0x1F) },
        { 0x00DE, new("Razer Viper V3 Pro SE (Wired)", 0x1F) },
        { 0x00DF, new("Razer Viper V3 Pro SE", 0x1F, 60) },
        { 0x00E0, new("Razer Orochi V2 2026", 0x1F, 400, ReportsCharging: false) },
        { 0x00E5, new("Razer Viper V4 Pro (Wired)", 0x1F, 60) },
        { 0x00E6, new("Razer Viper V4 Pro", 0x1F, 60) },
        { 0x0258, new("Razer BlackWidow V3 Mini HyperSpeed (Wired)", 0x1F) },
        { 0x025A, new("Razer BlackWidow V3 Pro (Wired)", 0x3F) },
        { 0x025C, new("Razer BlackWidow V3 Pro", 0x9F) },
        { 0x0271, new("Razer BlackWidow V3 Mini HyperSpeed", 0x9F) },
        { 0x0290, new("Razer DeathStalker V2 Pro", 0x9F) },
        { 0x0292, new("Razer DeathStalker V2 Pro (Wired)", 0x1F) },
        { 0x0296, new("Razer DeathStalker V2 Pro TKL", 0x9F) },
        { 0x0298, new("Razer DeathStalker V2 Pro TKL (Wired)", 0x1F) },
        { 0x02B9, new("Razer BlackWidow V4 Mini HyperSpeed (Wired)", 0x1F) },
        { 0x02BA, new("Razer BlackWidow V4 Mini HyperSpeed", 0x9F) },
        { 0x02CD, new("Razer Joro", 0x1F) },
        { 0x02D2, new("Razer BlackWidow V4 Low Profile Tenkeyless HyperSpeed", 0x9F) },
        { 0x02D4, new("Razer BlackWidow V4 Low Profile Tenkeyless HyperSpeed (Wired)", 0x1F) },
        { 0x02D5, new("Razer BlackWidow V4 Tenkeyless HyperSpeed", 0x9F) },
        { 0x02D7, new("Razer BlackWidow V4 Tenkeyless HyperSpeed (Wired)", 0x1F) },
    };

    // Источник: Linux drivers/hid/hid-logitech-dj.c, hid-ids.h; Solaar lib/logitech_receiver/base_usb.py.
    internal static readonly HashSet<ushort> LogitechReceiverPids = new()
    {
        0xC52B, // Unifying
        0xC532, // Unifying Nano
        0xC539, // Lightspeed (G Pro / G903 / G703)
        0xC53A, // Lightspeed Powerplay
        0xC53D, // Lightspeed (G603 / G305)
        0xC53F, // Lightspeed (G305 / G Pro Wireless)
        0xC541, // Lightspeed (G915 / G915 TKL)
        0xC543, // Lightspeed
        0xC545, // Lightspeed (G502 X / G705)
        0xC547, // Lightspeed (G Pro X Superlight / Superlight 2)
        0xC548, // Logi Bolt
        0xC54D, // Lightspeed Pro X 2
        0xC52F, // Nano
    };

    // Беспроводные модели, подключённые кабелем напрямую; проводных здесь быть не должно.
    // Источник: Linux drivers/hid/hid-logitech-hidpp.c (hidpp_devices).
    internal static readonly HashSet<ushort> LogitechDirectPids = new()
    {
        0xC081, // G900
        0xC082, // G403 Wireless
        0xC086, // G903
        0xC087, // G703
        0xC088, // G Pro Wireless
        0xC08A, // MX Vertical
        0xC08D, // G502 Lightspeed
        0xC090, // G703 Hero
        0xC091, // G903 Hero
        0xC094, // Pro X Superlight
        0xC095, // G502 X Plus
        0xC098, // G502 X Lightspeed
        0xC09A, // Pro 2 Lightspeed
        0xC09B, // Pro X Superlight 2
        0xC343, // G915 TKL
    };

    internal enum SteelSeriesProtocol { Mouse, Rival3, Arctis7, Arctis9, NovaSteps, NovaPercent, NovaPro }

    /// <summary>Command — первый байт запроса: у мышей он разный на кабеле (0x92) и через донгл (0x92 | 0x40).</summary>
    internal readonly record struct SteelSeriesSpec(string Name, SteelSeriesProtocol Protocol, byte Command);

    // Источники: rivalcfg rivalcfg/devices/{aerox3,aerox5,aerox9,prime}_wireless_{wired,wireless}.py, rival3_wireless*.py;
    // Linux drivers/hid/hid-steelseries-arctis.c; HeadsetControl lib/devices/steelseries_arctis_{7_plus,nova_7,nova_pro_wireless}.hpp.
    internal static readonly Dictionary<ushort, SteelSeriesSpec> SteelSeriesDevices = new()
    {
        { 0x1838, new("SteelSeries Aerox 3 Wireless", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x183A, new("SteelSeries Aerox 3 Wireless (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1878, new("SteelSeries Aerox 3 Wireless CS2 Dragon Lore Edition", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x187A, new("SteelSeries Aerox 3 Wireless CS2 Dragon Lore Edition (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1852, new("SteelSeries Aerox 5 Wireless", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x1854, new("SteelSeries Aerox 5 Wireless (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x185C, new("SteelSeries Aerox 5 Wireless Destiny 2 Edition", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x185E, new("SteelSeries Aerox 5 Wireless Destiny 2 Edition (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1860, new("SteelSeries Aerox 5 Wireless Diablo IV Edition", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x1862, new("SteelSeries Aerox 5 Wireless Diablo IV Edition (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1858, new("SteelSeries Aerox 9 Wireless", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x185A, new("SteelSeries Aerox 9 Wireless (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1874, new("SteelSeries Aerox 9 Wireless WoW Edition", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x1876, new("SteelSeries Aerox 9 Wireless WoW Edition (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1840, new("SteelSeries Prime Wireless", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x1842, new("SteelSeries Prime Wireless (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1848, new("SteelSeries Prime Mini Wireless", SteelSeriesProtocol.Mouse, 0xD2) },
        { 0x184A, new("SteelSeries Prime Mini Wireless (Wired)", SteelSeriesProtocol.Mouse, 0x92) },
        { 0x1830, new("SteelSeries Rival 3 Wireless", SteelSeriesProtocol.Rival3, 0xAA) },
        { 0x1872, new("SteelSeries Rival 3 Wireless Gen 2", SteelSeriesProtocol.Rival3, 0xAA) },
        { 0x12AD, new("SteelSeries Arctis 7", SteelSeriesProtocol.Arctis7, 0x18) },
        { 0x12C2, new("SteelSeries Arctis 9", SteelSeriesProtocol.Arctis9, 0x20) },
        { 0x220E, new("SteelSeries Arctis 7+", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x2212, new("SteelSeries Arctis 7+ PS5", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x2216, new("SteelSeries Arctis 7+ Xbox", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x2236, new("SteelSeries Arctis 7+ Destiny Edition", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x2202, new("SteelSeries Arctis Nova 7", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x2206, new("SteelSeries Arctis Nova 7X", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x22A4, new("SteelSeries Arctis Nova 7X", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x223A, new("SteelSeries Arctis Nova 7 Diablo IV Edition", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x227A, new("SteelSeries Arctis Nova 7 WoW Edition", SteelSeriesProtocol.NovaSteps, 0xB0) },
        { 0x22A1, new("SteelSeries Arctis Nova 7", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x22A5, new("SteelSeries Arctis Nova 7X", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x22A7, new("SteelSeries Arctis Nova 7P", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x22A9, new("SteelSeries Arctis Nova 7 Diablo IV Edition", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x227E, new("SteelSeries Arctis Nova 7 Gen 2", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x2258, new("SteelSeries Arctis Nova 7X Gen 2", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x229E, new("SteelSeries Arctis Nova 7X Gen 2", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x22AD, new("SteelSeries Arctis Nova 7X Gen 2", SteelSeriesProtocol.NovaPercent, 0xB0) },
        { 0x12E0, new("SteelSeries Arctis Nova Pro Wireless", SteelSeriesProtocol.NovaPro, 0xB0) },
        { 0x12E5, new("SteelSeries Arctis Nova Pro Wireless X", SteelSeriesProtocol.NovaPro, 0xB0) },
    };

    /// <summary>
    /// Адрес Bragi: 0x08 — само подключённое устройство или донгл, 0x09 и дальше — устройства за донглом.
    /// Targets == null — донгл на несколько устройств: сопряжённые слоты спрашиваем у него самого.
    /// </summary>
    internal readonly record struct CorsairSpec(string Name, bool IsHeadset, byte[]? Targets);

    private static readonly byte[] CorsairSelf = { 0x08 };
    private static readonly byte[] CorsairBehindReceiver = { 0x09 };

    // Источники: ckb-next src/daemon/usb.h (USES_BRAGI), bragi_proto.h, usb_bragi.c; OpenLinkHub src/devices/devices.go,
    // slipstream, katarproW, headsetdongle; HeadsetControl lib/devices/corsair_virtuoso_xt.hpp.
    internal static readonly Dictionary<ushort, CorsairSpec> CorsairDevices = new()
    {
        { 0x1BA6, new("Corsair Slipstream Wireless", false, null) },
        { 0x1BDC, new("Corsair Slipstream Wireless", false, null) },
        { 0x2B00, new("Corsair Slipstream Wireless", false, null) },
        { 0x1B62, new("Corsair K57 RGB Wireless", false, null) },
        { 0x1B65, new("Corsair Harpoon RGB Wireless", false, null) },
        { 0x1B66, new("Corsair Ironclaw RGB Wireless", false, null) },
        { 0x1B7F, new("Corsair Dark Core RGB Pro SE", false, null) },
        { 0x1B81, new("Corsair Dark Core RGB Pro", false, null) },
        { 0x1B94, new("Corsair Katar Pro Wireless", false, CorsairBehindReceiver) },
        { 0x1B4C, new("Corsair Ironclaw RGB Wireless (Wired)", false, CorsairSelf) },
        { 0x1B5E, new("Corsair Harpoon RGB Wireless (Wired)", false, CorsairSelf) },
        { 0x1B7E, new("Corsair Dark Core RGB Pro SE (Wired)", false, CorsairSelf) },
        { 0x1B80, new("Corsair Dark Core RGB Pro (Wired)", false, CorsairSelf) },
        { 0x0A3E, new("Corsair Virtuoso SE", true, CorsairBehindReceiver) },
        { 0x0A40, new("Corsair Virtuoso", true, CorsairBehindReceiver) },
        { 0x0A42, new("Corsair Virtuoso", true, CorsairBehindReceiver) },
        { 0x0A64, new("Corsair Virtuoso RGB Wireless XT", true, CorsairBehindReceiver) },
        { 0x0A6B, new("Corsair HS80 RGB Wireless", true, CorsairBehindReceiver) },
        { 0x0A3D, new("Corsair Virtuoso SE (Wired)", true, new byte[] { 0x09, 0x08 }) },
        { 0x0A41, new("Corsair Virtuoso (Wired)", true, CorsairSelf) },
        { 0x0A43, new("Corsair Virtuoso (Wired)", true, CorsairSelf) },
        { 0x0A62, new("Corsair Virtuoso RGB Wireless XT (Wired)", true, CorsairSelf) },
        { 0x0A69, new("Corsair HS80 RGB Wireless (Wired)", true, CorsairSelf) },
    };

    // Источник: Linux drivers/hid/hid-playstation.c, hid-ids.h.
    private static readonly Dictionary<ushort, (string Name, bool IsDualSense)> SonyGamepadPids = new()
    {
        [0x0CE6] = ("Sony DualSense Controller", true),
        [0x0DF2] = ("Sony DualSense Edge Controller", true),
        [0x05C4] = ("Sony DualShock 4 Controller", false),
        [0x09CC] = ("Sony DualShock 4 v2 Controller", false),
    };

    // Bluetooth PnP battery properties: {104EA319-...} pid 2 first, then {49CD1F76-...} pid 10.
    private static readonly Guid[] BtBatteryPropertyFormats =
    {
        new("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
        new("49CD1F76-5626-4B17-A4E8-18B4AA1A2213"),
    };
    private static readonly uint[] BtBatteryPropertyIds = { 2, 10 };

    private static readonly TimeSpan DeviceLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly DeviceGuard _guard;
    private readonly Func<DateTime> _clock;
    private readonly Func<IReadOnlyList<PollStage>> _discover;
    private readonly ConcurrentDictionary<string, LogitechSlot> _logitechSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AttackSharkBatteryWatcher> _attackSharkWatchers = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<WirelessBatteryInfo> _devices = Array.Empty<WirelessBatteryInfo>();
    private IReadOnlyList<WirelessBatteryInfo> _diagnostics = Array.Empty<WirelessBatteryInfo>();
    private DateTime _lastRefreshUtc;
    private string? _lastError;
    private volatile bool _disposed;

    public WirelessBatteryService() : this(null, null, DeviceLimit) { }

    internal WirelessBatteryService(Func<IReadOnlyList<PollStage>>? discover, Func<DateTime>? clock, TimeSpan deviceLimit)
    {
        _discover = discover ?? DiscoverStages;
        _clock = clock ?? (() => DateTime.UtcNow);
        _guard = new DeviceGuard(deviceLimit);
    }

    public event Action<IReadOnlyList<WirelessBatteryInfo>>? Updated;

    public DateTime LastRefreshUtc { get { lock (_sync) return _lastRefreshUtc; } }
    public string? LastError { get { lock (_sync) return _lastError; } }
    public IReadOnlyList<WirelessBatteryInfo> GetDevices() { lock (_sync) return _devices; }
    public IReadOnlyList<WirelessBatteryInfo> GetDiagnostics() { lock (_sync) return _diagnostics; }

    public async Task<IReadOnlyList<WirelessBatteryInfo>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Опрос уже идёт: вставать в очередь незачем, его результат придёт через Updated.
        if (!await _refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            DropStale();
            return GetDevices();
        }
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            (List<WirelessBatteryInfo> Supported, List<WirelessBatteryInfo> Diagnostics) collected;
            try
            {
                collected = await Task.Run(() => Collect(cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lock (_sync) _lastError = ex.GetType().Name + ": " + ex.Message;
                DropStale();
                return GetDevices();
            }

            IReadOnlyList<WirelessBatteryInfo> devices = Array.AsReadOnly(Deduplicate(collected.Supported).ToArray());
            IReadOnlyList<WirelessBatteryInfo> diagnostics = Array.AsReadOnly(collected.Diagnostics.ToArray());

            lock (_sync)
            {
                _devices = devices;
                _diagnostics = diagnostics;
                LatestDevices = devices;
                _lastRefreshUtc = _clock();
                Interlocked.Exchange(ref _latestRefreshTicks, _lastRefreshUtc.Ticks);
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

    /// <summary>Забывает показанные значения: опрос приостановлен или данные устарели.</summary>
    public void Clear()
    {
        IReadOnlyList<WirelessBatteryInfo> none = Array.Empty<WirelessBatteryInfo>();
        lock (_sync)
        {
            if (_devices.Count == 0) return;
            _devices = none;
            LatestDevices = none;
        }
        Updated?.Invoke(none);
    }

    private void DropStale()
    {
        if (_clock() - LastRefreshUtc > StaleAfter) Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var watcher in _attackSharkWatchers.Values) watcher.Dispose();
        _attackSharkWatchers.Clear();
    }

    /// <summary>
    /// Одно устройство может прийти из двух источников (HID или XInput и Bluetooth PnP), а две одинаковые мыши — это два устройства.
    /// Поэтому сливаются только записи с одним Bluetooth-адресом либо с одним именем, если таких ровно по одной в каждом источнике.
    /// </summary>
    internal static List<WirelessBatteryInfo> Deduplicate(IReadOnlyList<WirelessBatteryInfo> list)
    {
        // Профили одного Bluetooth-устройства — отдельные узлы PnP с общим адресом; имя устройства — у узла DEV_.
        var unique = list
            .GroupBy(d => d.Transport == BluetoothTransport ? BluetoothAddress(d.DeviceId) ?? d.DeviceId : d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(d => d.DeviceId.Contains("\\DEV_", StringComparison.OrdinalIgnoreCase)) ?? g.First())
            .ToList();

        bool SameName(WirelessBatteryInfo a, WirelessBatteryInfo b) => string.Equals(a.Name.Trim(), b.Name.Trim(), StringComparison.OrdinalIgnoreCase);
        bool OnlyOne(WirelessBatteryInfo d) => unique.Count(x => x.Transport == d.Transport && SameName(x, d)) == 1;
        bool SameDevice(WirelessBatteryInfo bluetooth, WirelessBatteryInfo other)
        {
            string? address = BluetoothAddress(other.PhysicalId);
            if (address != null) return address == BluetoothAddress(bluetooth.DeviceId);
            return SameName(bluetooth, other) && OnlyOne(bluetooth) && OnlyOne(other);
        }

        // XInput знает только четыре ступени заряда, поэтому точный процент Bluetooth важнее; HID производителя важнее Bluetooth.
        var result = unique.Where(d => d.Transport == BluetoothTransport
            ? !unique.Any(o => o.Transport != BluetoothTransport && o.Transport != XboxTransport && SameDevice(d, o))
            : d.Transport != XboxTransport || !unique.Any(o => o.Transport == BluetoothTransport && SameDevice(o, d))).ToList();

        foreach (var same in result.GroupBy(d => d.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
        {
            // Порядок по DeviceId, чтобы номера не менялись местами между опросами.
            int number = 0;
            foreach (var d in same.OrderBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase))
                if (++number > 1) result[result.IndexOf(d)] = d with { Name = d.Name.Trim() + " #" + number };
        }
        return result;
    }

    private static readonly Regex BluetoothAddressPattern = new(@"(?<=[_&])[0-9A-F]{12}(?=[_\\]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Адрес из идентификатора узла: BTHENUM\DEV_A1B2C3D4E5F6\… или BTHENUM\{…}_VID&amp;…\7&amp;…&amp;A1B2C3D4E5F6_C00000000.</summary>
    internal static string? BluetoothAddress(string? instanceId)
    {
        if (instanceId == null || !instanceId.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) return null;
        string address = BluetoothAddressPattern.Match(instanceId).Value.ToUpperInvariant();
        return address.Length == 0 || address == "000000000000" ? null : address;
    }

    // ---------------------------------------------------------------------------------------------
    // Discovery orchestration
    // ---------------------------------------------------------------------------------------------

    /// <summary>Опрос одного физического устройства (или одного системного источника).</summary>
    internal sealed record PollStage(string Key, string Transport, Func<CancellationToken, List<WirelessBatteryInfo>> Read);

    /// <summary>
    /// Выполняет опрос на отдельном потоке и ждёт его ограниченное время. Если драйвер так и не завершает запрос, поток остаётся
    /// ждать вместе со своим дескриптором, буфером и OVERLAPPED — освобождать их до ответа ядра нельзя, — его результат
    /// отбрасывается, а устройство пропускается, пока поток не вернётся.
    /// </summary>
    internal sealed class DeviceGuard
    {
        private readonly ConcurrentDictionary<string, byte> _busy = new(StringComparer.OrdinalIgnoreCase);
        private readonly TimeSpan _limit;

        public DeviceGuard(TimeSpan limit) => _limit = limit;

        public bool TryRun<T>(string key, Func<T> work, out T? result)
        {
            result = default;
            if (!_busy.TryAdd(key, 0)) return false;

            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                T? value = default;
                Exception? error = null;
                try { value = work(); }
                catch (Exception ex) { error = ex; }
                _busy.TryRemove(key, out _);
                if (error == null) done.SetResult(value!);
                else done.SetException(error);
            })
            { IsBackground = true, Name = "PulseEye.HidBattery" };
            thread.Start();

            if (Task.WaitAny(new Task[] { done.Task }, _limit) < 0)
            {
                _ = done.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return false;
            }
            result = done.Task.GetAwaiter().GetResult();
            return true;
        }
    }

    private (List<WirelessBatteryInfo> Supported, List<WirelessBatteryInfo> Diagnostics) Collect(CancellationToken ct)
    {
        var diagnostics = new List<WirelessBatteryInfo>();
        foreach (var stage in _discover())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (_guard.TryRun(stage.Key, () => stage.Read(ct), out var found)) diagnostics.AddRange(found!);
                else diagnostics.Add(StageFailure(stage, WirelessBatteryStatus.NotResponding, "the driver has not completed the request"));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                diagnostics.Add(StageFailure(stage, WirelessBatteryStatus.Error, ex.GetType().Name + ": " + ex.Message));
            }
        }
        return (diagnostics.Where(d => d.ReportsLevel).ToList(), diagnostics);
    }

    private static WirelessBatteryInfo StageFailure(PollStage stage, string status, string detail) => new()
    {
        DeviceId = stage.Key,
        Name = stage.Transport,
        Transport = stage.Transport,
        IsSupported = false,
        Status = status,
        Detail = detail,
    };

    private IReadOnlyList<PollStage> DiscoverStages()
    {
        var stages = new List<PollStage>();
        if (_guard.TryRun("hid-enumeration", HidNative.EnumerateInterfaces, out var interfaces))
        {
            foreach (var device in GroupByDevice(interfaces!))
            {
                var parts = device.ToList();
                ushort vendor = parts[0].VendorId;
                stages.Add(new PollStage(device.Key, TransportOf(vendor), ct =>
                    ReadDevice(vendor, parts.Where(HidNative.ReadCapabilities).ToList(), ct)));
            }
        }
        stages.Add(new PollStage("xinput", XboxTransport, CollectXboxXInput));
        stages.Add(new PollStage("bluetooth", BluetoothTransport, CollectBluetooth));
        return stages;
    }

    /// <summary>
    /// Интерфейсы известных беспроводных устройств по физическим устройствам: одинаковые модели не сливаются в одну,
    /// а всё остальное (проводные клавиатуры и мыши, RGB-контроллеры) даже не открывается.
    /// </summary>
    internal static List<IGrouping<string, HidNative.HidInterface>> GroupByDevice(IEnumerable<HidNative.HidInterface> interfaces) =>
        interfaces.Where(IsKnownDevice).GroupBy(hi => hi.PhysicalId, StringComparer.OrdinalIgnoreCase).ToList();

    internal static bool IsKnownDevice(HidNative.HidInterface hi) => hi.VendorId switch
    {
        RazerVendorId => RazerDevices.ContainsKey(hi.ProductId),
        LogitechVendorId => LogitechSlots(hi).Length > 0,
        SteelSeriesVendorId => SteelSeriesDevices.ContainsKey(hi.ProductId),
        CorsairVendorId => CorsairDevices.ContainsKey(hi.ProductId),
        SonyVendorId => SonyGamepadPids.ContainsKey(hi.ProductId),
        AttackSharkVendorId => AttackSharkProtocol.IsDevice(hi.VendorId, hi.ProductId),
        _ => false,
    };

    private static string TransportOf(ushort vendorId) => vendorId switch
    {
        RazerVendorId => RazerTransport,
        LogitechVendorId => LogitechTransport,
        SteelSeriesVendorId => SteelSeriesTransport,
        CorsairVendorId => CorsairTransport,
        AttackSharkVendorId => AttackSharkTransport,
        _ => SonyTransport,
    };

    private List<WirelessBatteryInfo> ReadDevice(ushort vendorId, List<HidNative.HidInterface> parts, CancellationToken ct) => vendorId switch
    {
        RazerVendorId => CollectRazer(parts, ct),
        LogitechVendorId => CollectLogitech(parts, ct),
        SteelSeriesVendorId => CollectSteelSeries(parts),
        CorsairVendorId => CollectCorsair(parts, ct),
        AttackSharkVendorId => CollectAttackShark(parts, ct),
        _ => CollectSony(parts),
    };

    /// <summary>
    /// Физическое устройство по цепочке родителей HID-узла: сам USB-прибор (без &amp;MI_) или узел Bluetooth.
    /// </summary>
    internal static string PhysicalDeviceId(IEnumerable<string> ancestors, string fallback)
    {
        foreach (string id in ancestors)
        {
            if (id.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) return id;
            if (id.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase)) return id;
        }
        return fallback;
    }

    /// <summary>HID поверх Bluetooth: классический (служба 0x1124) или BLE (служба 0x1812).</summary>
    private static bool IsBluetoothPath(string path) =>
        path.Contains("{00001124-", StringComparison.OrdinalIgnoreCase) || path.Contains("{00001812-", StringComparison.OrdinalIgnoreCase);

    private static WirelessBatteryInfo NewInfo(HidNative.HidInterface hi, string transport, string fallbackName, string suffix = "") => new()
    {
        DeviceId = hi.Path + suffix,
        PhysicalId = hi.PhysicalId,
        Name = string.IsNullOrWhiteSpace(hi.Product) ? fallbackName : hi.Product!.Trim(),
        Transport = transport,
        Status = WirelessBatteryStatus.NotResponding,
    };

    /// <summary>Обмен отчётами с одним устройством; в тестах подменяется.</summary>
    internal interface IHidPipe
    {
        bool Write(byte[] report, int timeoutMs);
        bool Read(byte[] buffer, int timeoutMs, out int got);
        bool SetFeature(byte[] report);
        bool GetFeature(byte[] report);
    }

    private sealed class NativePipe : IHidPipe, IDisposable
    {
        private readonly IntPtr _handle;
        private NativePipe(IntPtr handle) => _handle = handle;

        public static NativePipe? Open(string path) => HidNative.OpenOverlapped(path, out IntPtr handle) ? new NativePipe(handle) : null;
        public static NativePipe? OpenForFeatures(string path, out string mode) => HidNative.OpenForIo(path, out IntPtr handle, out mode) ? new NativePipe(handle) : null;

        public bool Write(byte[] report, int timeoutMs) => HidNative.WriteWithTimeout(_handle, report, timeoutMs);
        public bool Read(byte[] buffer, int timeoutMs, out int got) => HidNative.ReadWithTimeout(_handle, buffer, timeoutMs, out got);
        public bool SetFeature(byte[] report) => HidNative.SetFeature(_handle, report, report.Length);
        public bool GetFeature(byte[] report) => HidNative.GetFeature(_handle, report, report.Length);
        public void Dispose() => HidNative.Close(_handle);
    }

    private const int WriteTimeoutMs = 80;
    private const int FirstReplyTimeoutMs = 500;
    private const int NextReplyTimeoutMs = 300;

    /// <summary>Отправляет запрос и ждёт ответ именно на него: по тому же каналу идут уведомления и ответы другим программам.</summary>
    private static byte[]? Exchange(IHidPipe pipe, byte[] request, int inputLength, int timeoutMs, Func<byte[], bool> isReply)
    {
        if (!pipe.Write(request, WriteTimeoutMs)) return null;
        long deadline = Environment.TickCount64 + timeoutMs;
        byte[] buffer = new byte[inputLength];
        while (true)
        {
            int left = (int)(deadline - Environment.TickCount64);
            if (left <= 0 || !pipe.Read(buffer, left, out int got)) return null;
            byte[] reply = buffer[..got];
            if (isReply(reply)) return reply;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 1. Razer HID (Multi-PID, 91-byte feature report)
    // ---------------------------------------------------------------------------------------------

    private static List<WirelessBatteryInfo> CollectRazer(List<HidNative.HidInterface> parts, CancellationToken ct)
    {
        var result = new List<WirelessBatteryInfo>();
        var hi = parts.FirstOrDefault(p => p.FeatureReportByteLength == RazerReportLength);
        if (hi == null) return result;

        var spec = RazerDevices[hi.ProductId];
        using var pipe = NativePipe.OpenForFeatures(hi.Path, out string mode);
        result.Add(pipe == null
            ? NewInfo(hi, RazerTransport, spec.Name) with { Status = WirelessBatteryStatus.Error, Detail = "HID open failed (" + mode + ")" }
            : ReadRazerDevice(pipe, hi, spec, ct));
        return result;
    }

    internal static WirelessBatteryInfo ReadRazerDevice(IHidPipe pipe, HidNative.HidInterface hi, RazerSpec spec, CancellationToken ct = default)
    {
        var info = NewInfo(hi, RazerTransport, spec.Name);

        byte tid = spec.TransactionId;
        byte status = RazerCommand(pipe, tid, spec.WaitMs, RazerBatteryCommand, out byte[]? args, ct);
        // Другие идентификаторы — только если на документированный вообще не ответили: отказ устройства они не изменят.
        foreach (byte fallback in RazerFallbackTransactionIds)
        {
            if (status != RazerNoReply) break;
            if (fallback == spec.TransactionId) continue;
            tid = fallback;
            status = RazerCommand(pipe, tid, spec.WaitMs, RazerBatteryCommand, out args, ct);
        }

        if (status == RazerTimeout)
            return info with { Status = WirelessBatteryStatus.Sleeping, Detail = "the receiver cannot reach the device" };
        if (status != RazerOk || args is null)
            return info with { Detail = "no reply to battery query (status 0x" + status.ToString("X2") + ")" };

        int raw = args[1];
        if (raw == 0)
            return info with { Status = WirelessBatteryStatus.Sleeping, Detail = "raw level 0 (asleep or off)" };

        bool? charging = null;
        if (spec.ReportsCharging && RazerCommand(pipe, tid, spec.WaitMs, RazerChargingCommand, out byte[]? chArgs, ct) == RazerOk)
            charging = chArgs![1] == 1;

        return info with
        {
            Percent = Math.Clamp((raw * 100 + 127) / 255, 0, 100),
            IsCharging = charging,
            Status = WirelessBatteryStatus.Ok,
            Detail = "raw=" + raw,
        };
    }

    // Состояния ответа — driver/razercommon.h (RAZER_CMD_*).
    private const byte RazerNoReply = 0x00;
    private const byte RazerBusy = 0x01;
    private const byte RazerOk = 0x02;
    private const byte RazerTimeout = 0x04;

    private static byte RazerCommand(IHidPipe pipe, byte tid, int waitMs, byte id, out byte[]? args, CancellationToken ct)
    {
        args = null;

        byte[] request = new byte[RazerReportLength];
        request[0] = 0x00;
        request[2] = tid;
        request[6] = 0x02;
        request[7] = RazerClass;
        request[8] = id;

        byte crc = 0;
        for (int i = 3; i <= 88; i++) crc ^= request[i];
        request[89] = crc;

        if (!pipe.SetFeature(request)) return RazerNoReply;
        // Донгл отвечает после обмена с мышью по радио: перечитываем ответ, а не отправляем запрос заново.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(attempt == 0 ? waitMs : 30);

            byte[] response = new byte[RazerReportLength];
            if (!pipe.GetFeature(response)) return RazerNoReply;

            byte[] payload = new byte[90];
            Array.Copy(response, 1, payload, 0, 90);

            byte rcrc = 0;
            for (int i = 2; i < 88; i++) rcrc ^= payload[i];
            if (payload[88] != rcrc) continue;
            if (payload[1] != tid || payload[5] != 0x02 || payload[6] != RazerClass || payload[7] != id) continue;
            if (payload[0] is RazerNoReply or RazerBusy) continue;

            if (payload[0] == RazerOk)
            {
                args = new byte[80];
                Array.Copy(payload, 8, args, 0, 80);
            }
            return payload[0];
        }
        return RazerNoReply;
    }

    // ---------------------------------------------------------------------------------------------
    // 2. Logitech HID++ 2.0 (Unifying / Logi Bolt / Lightspeed / Direct)
    // ---------------------------------------------------------------------------------------------

    private static readonly TimeSpan EmptySlotPause = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DeviceNameLifetime = TimeSpan.FromMinutes(10);

    // Свободные идентификаторы программ HID++: 1 — ядро Linux, 7 — OpenRGB, A — LGSTrayEx, B — Solaar, D — G HUB, F — прошивки Logitech.
    private static readonly byte[] HidppSoftwareIds = { 0x08, 0x09, 0x0C, 0x0E };
    private static int _hidppRequests;

    /// <summary>Что известно о слоте ресивера между опросами.</summary>
    internal sealed class LogitechSlot
    {
        public ushort FeatureId;
        public string? Name;
        public DateTime NameReadUtc;
        public int? Percent;
        public DateTime SilentUntilUtc;
    }

    /// <summary>Номера устройств HID++ на интерфейсе; пусто — устройство не беспроводное, и запросы ему не нужны.</summary>
    internal static byte[] LogitechSlots(HidNative.HidInterface hi)
    {
        if (LogitechReceiverPids.Contains(hi.ProductId)) return new byte[] { 1, 2, 3, 4, 5, 6 };
        // Диапазоны Bluetooth PID — Solaar lib/logitech_receiver/base_usb.py.
        bool bluetooth = IsBluetoothPath(hi.Path) && hi.ProductId is (>= 0xB012 and <= 0xB0FF) or (>= 0xB317 and <= 0xB3FF);
        return bluetooth || LogitechDirectPids.Contains(hi.ProductId) ? new byte[] { 0xFF } : Array.Empty<byte>();
    }

    /// <summary>Из короткого (7 байт) и длинного (20 байт) интерфейсов одного устройства нужен один: длинный понимают все устройства HID++ 2.0.</summary>
    internal static HidNative.HidInterface? SelectHidppInterface(IEnumerable<HidNative.HidInterface> parts) => parts
        .Where(hi => hi.UsagePage == 0xFF00 && hi.OutputReportByteLength is 7 or 20 && hi.InputReportByteLength is 7 or 20)
        .OrderByDescending(hi => hi.OutputReportByteLength)
        .FirstOrDefault();

    private List<WirelessBatteryInfo> CollectLogitech(List<HidNative.HidInterface> parts, CancellationToken ct)
    {
        var result = new List<WirelessBatteryInfo>();
        var hi = SelectHidppInterface(parts);
        if (hi == null) return result;
        using var pipe = NativePipe.Open(hi.Path);
        if (pipe == null) return result;

        foreach (byte devIdx in LogitechSlots(hi))
        {
            ct.ThrowIfCancellationRequested();
            var slot = _logitechSlots.GetOrAdd(hi.Path + "#slot" + devIdx, _ => new LogitechSlot());
            if (ReadLogitechSlot(pipe, hi, devIdx, slot, _clock()) is { } info) result.Add(info);
        }
        return result;
    }

    internal static WirelessBatteryInfo? ReadLogitechSlot(IHidPipe pipe, HidNative.HidInterface hi, byte devIdx, LogitechSlot slot, DateTime nowUtc)
    {
        if (nowUtc < slot.SilentUntilUtc) return null;
        int reportLen = hi.OutputReportByteLength >= 20 ? 20 : 7;
        var info = NewInfo(hi, LogitechTransport, $"Logitech HID++ #{devIdx}", "#slot" + devIdx);

        // 1) Ищем фичу батареи через IRoot (featureIndex=0x00, fn=0x00 getFeature(featureId)):
        //    0x1004 Unified Battery -> 0x1000 Battery Status -> 0x1001 Battery Voltage. Найденную в прошлый раз спрашиваем первой.
        ushort[] batteryFeatures = { 0x1004, 0x1000, 0x1001 };
        ushort foundFeatureId = 0;
        byte foundFeatureIdx = 0;
        int timeout = FirstReplyTimeoutMs;
        foreach (ushort fid in batteryFeatures.OrderBy(f => f == slot.FeatureId ? 0 : 1))
        {
            var lookup = HidppExchange(pipe, reportLen, devIdx, 0x00, 0x00, (byte)(fid >> 8), (byte)(fid & 0xFF), timeout, out var resp);
            if (lookup == HidppResult.NoReply)
            {
                // Молчание — слот пуст или устройство спит; следующие запросы ждали бы столько же.
                if (slot.Name != null) return info with { Name = slot.Name, Status = WirelessBatteryStatus.Sleeping };
                slot.SilentUntilUtc = nowUtc + EmptySlotPause;
                return null;
            }
            if (lookup == HidppResult.Error) return null;
            timeout = NextReplyTimeoutMs;
            if (resp[4] != 0)
            {
                foundFeatureId = fid;
                foundFeatureIdx = resp[4];
                break;
            }
        }
        if (foundFeatureIdx == 0)
        {
            slot.SilentUntilUtc = nowUtc + EmptySlotPause;
            return null;
        }
        slot.FeatureId = foundFeatureId;

        // 2) Читаем статус батареи (fn 0x01 для 0x1004, fn 0x00 для 0x1000/0x1001).
        byte statusFn = foundFeatureId == 0x1004 ? (byte)0x01 : (byte)0x00;
        if (HidppExchange(pipe, reportLen, devIdx, foundFeatureIdx, statusFn, 0, 0, timeout, out var batResp) != HidppResult.Reply)
            return info with { Name = slot.Name ?? info.Name, Detail = $"no reply to HID++ feature 0x{foundFeatureId:X4}" };

        bool known = ParseLogitechBattery(foundFeatureId, batResp.AsSpan(4), out int? percent, out bool isCharging);

        // 3) Имя устройства (feature 0x0005 GetDeviceName) — если не ответит, берём ProductString. Перед тем как взять
        //    запомненный заряд, имя проверяем заново: в слот могли сопрячь другое устройство.
        bool needsRememberedLevel = known && percent == null;
        if (slot.Name == null || needsRememberedLevel || nowUtc - slot.NameReadUtc > DeviceNameLifetime)
        {
            string? fresh = TryReadLogitechDeviceName(pipe, reportLen, devIdx);
            if (fresh == null ? needsRememberedLevel : fresh != slot.Name) slot.Percent = null;
            if (fresh != null) (slot.Name, slot.NameReadUtc) = (fresh, nowUtc);
        }

        string detail = $"HID++ 2.0 feature 0x{foundFeatureId:X4} slot={devIdx}";
        if (percent != null) slot.Percent = percent;
        else if (needsRememberedLevel && slot.Percent != null) (percent, detail) = (slot.Percent, detail + ", level before charging");

        return info with
        {
            Name = slot.Name ?? info.Name,
            Percent = percent,
            IsCharging = known ? isCharging : null,
            Status = percent == null ? WirelessBatteryStatus.NoLevel : WirelessBatteryStatus.Ok,
            Detail = detail,
        };
    }

    private static string? TryReadLogitechDeviceName(IHidPipe pipe, int reportLen, byte devIdx)
    {
        if (HidppExchange(pipe, reportLen, devIdx, 0x00, 0x00, 0x00, 0x05, NextReplyTimeoutMs, out var rootResp) != HidppResult.Reply || rootResp[4] == 0)
            return null;
        byte nameIdx = rootResp[4];
        if (HidppExchange(pipe, reportLen, devIdx, nameIdx, 0x00, 0, 0, NextReplyTimeoutMs, out var lenResp) != HidppResult.Reply || lenResp[4] == 0)
            return null;
        int totalLen = Math.Min((int)lenResp[4], 48);
        var bytes = new List<byte>(totalLen);
        while (bytes.Count < totalLen)
        {
            // Половина имени выглядела бы как другое устройство, поэтому без любого из кусков имени нет.
            if (HidppExchange(pipe, reportLen, devIdx, nameIdx, 0x01, (byte)bytes.Count, 0, NextReplyTimeoutMs, out var chResp) != HidppResult.Reply)
                return null;
            bytes.AddRange(chResp.Skip(4).Take(totalLen - bytes.Count));
        }
        string decoded = Encoding.UTF8.GetString(bytes.ToArray()).Trim('\0', ' ');
        return decoded.Length > 0 ? decoded : null;
    }

    internal enum HidppResult { Reply, Error, NoReply }

    /// <summary>
    /// Один запрос HID++. Ответ принимается только с тем же индексом фичи, функцией и идентификатором программы, а идентификатор
    /// меняется от запроса к запросу, поэтому опоздавший ответ на прошлый запрос не сойдёт за ответ на текущий.
    /// </summary>
    internal static HidppResult HidppExchange(IHidPipe pipe, int reportLen, byte devIdx, byte featureIdx, byte functionIdx, byte p0, byte p1, int timeoutMs, out byte[] response)
    {
        byte swId = HidppSoftwareIds[(uint)Interlocked.Increment(ref _hidppRequests) % (uint)HidppSoftwareIds.Length];
        byte[] req = new byte[reportLen];
        req[0] = reportLen == 20 ? (byte)0x11 : (byte)0x10;
        req[1] = devIdx;
        req[2] = featureIdx;
        req[3] = (byte)((functionIdx << 4) | swId);
        req[4] = p0;
        req[5] = p1;

        // Ошибка: HID++ 2.0 (0xFF) или HID++ 1.0 (0x8F), дальше — индекс фичи и функция отклонённого запроса.
        bool IsError(byte[] r) => r[2] is 0xFF or 0x8F && r[3] == featureIdx && r[4] == req[3];
        byte[]? reply = Exchange(pipe, req, 20, timeoutMs, r => r.Length >= 7 && r[1] == devIdx && (IsError(r) || (r[2] == featureIdx && r[3] == req[3])));

        response = reply ?? Array.Empty<byte>();
        return reply == null ? HidppResult.NoReply : IsError(reply) ? HidppResult.Error : HidppResult.Reply;
    }

    /// <summary>Чистый парсер ответа Logitech HID++ 2.0 (0x1004 Unified Battery, 0x1000 Battery Status, 0x1001 Battery Voltage).</summary>
    public static bool TryParseLogitechHidppBattery(ushort featureId, ReadOnlySpan<byte> payload, out int percent, out bool isCharging)
    {
        bool known = ParseLogitechBattery(featureId, payload, out int? level, out isCharging);
        percent = level ?? 0;
        return known && level != null;
    }

    /// <summary>
    /// false — ответ не описывает батарею или сообщает о сбое; percent == null — устройство заряжается, но уровня не сообщает.
    /// Источники: Linux drivers/hid/hid-logitech-hidpp.c (hidpp20_*_map_status_*), Solaar lib/logitech_receiver/hidpp20.py.
    /// </summary>
    internal static bool ParseLogitechBattery(ushort featureId, ReadOnlySpan<byte> payload, out int? percent, out bool isCharging)
    {
        percent = null;
        isCharging = false;
        if (payload.Length < 3) return false;

        if (featureId == 0x1004) // Unified Battery: [0]=state_of_charge(0..100), [1]=battery_level_flags, [2]=charging_status
        {
            int soc = payload[0];
            if (soc > 100) return false;
            byte flags = payload[1];
            // Без процента устройство сообщает ступень; значения ступеней — как в Solaar.
            percent = soc > 0 ? soc : (flags & 0x08) != 0 ? 90 : (flags & 0x04) != 0 ? 50 : (flags & 0x02) != 0 ? 20 : (flags & 0x01) != 0 ? 5 : null;
            isCharging = payload[2] is 1 or 2; // 3 — заряжено, 4 — ошибка зарядки
            return percent != null || isCharging;
        }
        if (featureId == 0x1000) // Battery Status: [0]=discharge_level(0..100), [1]=next_level, [2]=status
        {
            int pct = payload[0];
            if (pct > 100) return false;
            switch (payload[2])
            {
                case 0: // от батареи
                    if (pct == 0) return false;
                    percent = pct;
                    return true;
                case 1 or 2 or 4: // заряжается; уровень в это время обычно 0 — «неизвестно»
                    if (pct > 0) percent = pct;
                    isCharging = true;
                    return true;
                case 3: // заряжено
                    percent = 100;
                    return true;
                default: // не та батарея, перегрев, сбой зарядки
                    return false;
            }
        }
        if (featureId == 0x1001) // Battery Voltage: [0..1]=big-endian mV, [2]=flags
        {
            int mv = (payload[0] << 8) | payload[1];
            if (mv < 3000 || mv > 4500) return false;
            byte flags = payload[2];
            if ((flags & 0x80) == 0) { percent = VoltageMvToPercent(mv); return true; }
            switch (flags & 0x07) // внешнее питание
            {
                case 0: percent = VoltageMvToPercent(mv); isCharging = true; return true;
                case 1: percent = 100; return true;
                case 2: percent = VoltageMvToPercent(mv); return true;
                default: return false;
            }
        }
        return false;
    }

    /// <summary>Кривая разряда 1S Li-Ion (3500..4186 мВ → 0..100%) для Logitech 0x1001: Solaar lib/logitech_receiver/hidpp20.py.</summary>
    public static int VoltageMvToPercent(int mv)
    {
        (int V, int P)[] curve =
        {
            (4186, 100), (4067, 90), (3989, 80), (3922, 70), (3859, 60), (3811, 50), (3778, 40),
            (3751, 30), (3717, 20), (3671, 10), (3646, 5), (3579, 2), (3500, 0),
        };
        if (mv >= curve[0].V) return 100;
        if (mv <= curve[^1].V) return 0;
        for (int i = 1; i < curve.Length; i++)
        {
            if (mv >= curve[i].V)
            {
                double t = (mv - curve[i].V) / (double)(curve[i - 1].V - curve[i].V);
                return Math.Clamp((int)Math.Round(curve[i].P + (curve[i - 1].P - curve[i].P) * t), 0, 100);
            }
        }
        return 0;
    }

    // ---------------------------------------------------------------------------------------------
    // 3. SteelSeries HID (VID_1038)
    // ---------------------------------------------------------------------------------------------

    private static List<WirelessBatteryInfo> CollectSteelSeries(List<HidNative.HidInterface> parts)
    {
        var result = new List<WirelessBatteryInfo>();
        if (parts.Count == 0) return result;
        var spec = SteelSeriesDevices[parts[0].ProductId];
        var hi = parts.FirstOrDefault(p => IsSteelSeriesInterface(p, spec.Protocol));
        if (hi == null) return result;
        using var pipe = NativePipe.Open(hi.Path);
        if (pipe != null) result.Add(ReadSteelSeriesDevice(pipe, hi, spec));
        return result;
    }

    /// <summary>Интерфейс, который понимает запрос батареи: номера и usage — из тех же источников, что и таблица.</summary>
    internal static bool IsSteelSeriesInterface(HidNative.HidInterface hi, SteelSeriesProtocol protocol)
    {
        if (hi.UsagePage < 0xFF00 || hi.OutputReportByteLength < 3 || hi.InputReportByteLength < 3) return false;
        bool Interface(int number) => hi.Path.Contains($"&mi_{number:x2}", StringComparison.OrdinalIgnoreCase);
        return protocol switch
        {
            SteelSeriesProtocol.Mouse or SteelSeriesProtocol.Rival3 => Interface(3),
            SteelSeriesProtocol.Arctis7 => Interface(5) && hi.UsagePage == 0xFF43 && hi.Usage == 0x0202,
            SteelSeriesProtocol.Arctis9 => Interface(0),
            SteelSeriesProtocol.NovaSteps or SteelSeriesProtocol.NovaPercent => Interface(3) && hi.UsagePage == 0xFFC0 && hi.Usage == 1,
            SteelSeriesProtocol.NovaPro => Interface(4),
            _ => false,
        };
    }

    internal static WirelessBatteryInfo ReadSteelSeriesDevice(IHidPipe pipe, HidNative.HidInterface hi, SteelSeriesSpec spec)
    {
        var info = NewInfo(hi, SteelSeriesTransport, spec.Name) with { Detail = $"PID=0x{hi.ProductId:X4}" };

        var state = SteelSeriesReply.Unrelated;
        int percent = 0;
        bool? charging = null;
        bool Ask(params byte[] command)
        {
            byte[] request = new byte[Math.Max(hi.OutputReportByteLength, command.Length)];
            command.CopyTo(request, 0);
            return Exchange(pipe, request, hi.InputReportByteLength, FirstReplyTimeoutMs, r =>
                (state = ParseSteelSeriesReply(spec.Protocol, command[1], r, out percent, out charging)) != SteelSeriesReply.Unrelated) != null;
        }

        bool answered;
        switch (spec.Protocol)
        {
            case SteelSeriesProtocol.Arctis7:
                // Заряд выключенных наушников приёмник отдаёт из памяти, поэтому сначала спрашиваем, на связи ли они.
                answered = Ask(0x06, 0x14);
                if (answered && state != SteelSeriesReply.Offline)
                {
                    Thread.Sleep(10); // второй запрос вплотную к первому возвращает старый буфер
                    answered = Ask(0x06, spec.Command);
                }
                break;
            case SteelSeriesProtocol.NovaPro: answered = Ask(0x06, spec.Command); break;
            case SteelSeriesProtocol.Rival3: answered = Ask(0x00, spec.Command, 0x01); break;
            default: answered = Ask(0x00, spec.Command); break;
        }

        if (!answered) return info;
        return state switch
        {
            SteelSeriesReply.Level => info with { Percent = percent, IsCharging = charging, Status = WirelessBatteryStatus.Ok },
            SteelSeriesReply.Offline => info with { Status = WirelessBatteryStatus.Sleeping },
            _ => info with { Status = WirelessBatteryStatus.NoLevel },
        };
    }

    internal enum SteelSeriesReply { Unrelated, Offline, NoLevel, Level }

    /// <summary>
    /// Разбор ответа SteelSeries вместе с ведущим байтом report ID. Значение вне известной шкалы — не уровень.
    /// Ответы мышей, в том числе выключенной (40 FF), — rivalcfg issue 187; остальные — источники у <see cref="SteelSeriesDevices"/>.
    /// </summary>
    internal static SteelSeriesReply ParseSteelSeriesReply(SteelSeriesProtocol protocol, byte command, ReadOnlySpan<byte> r, out int percent, out bool? isCharging)
    {
        percent = 0;
        isCharging = null;
        switch (protocol)
        {
            case SteelSeriesProtocol.Mouse:
                if (r.Length < 3) return SteelSeriesReply.Unrelated;
                if (r[2] == 0xFF && (r[1] == 0x40 || r[1] == command)) return SteelSeriesReply.Offline;
                if (r[1] != command) return SteelSeriesReply.Unrelated;
                return TryParseSteelSeriesBattery(r, 2, out percent, out isCharging) ? SteelSeriesReply.Level : SteelSeriesReply.NoLevel;

            case SteelSeriesProtocol.Rival3: // [1]=уровень 1..100, [2]=0, [3]=зарядка, дальше нули; эха команды нет
                if (r.Length < 4 || r[1] is 0 or > 100 || r[2] != 0 || r[4..].ContainsAnyExcept((byte)0)) return SteelSeriesReply.Unrelated;
                percent = r[1];
                isCharging = r[3] != 0;
                return SteelSeriesReply.Level;

            case SteelSeriesProtocol.Arctis7:
                if (r.Length < 3 || r[0] != 0x06 || r[1] != command) return SteelSeriesReply.Unrelated;
                if (command == 0x14) return r[2] == 0x03 ? SteelSeriesReply.NoLevel : SteelSeriesReply.Offline;
                percent = Math.Min((int)r[2], 100); // прошивка иногда завышает
                return SteelSeriesReply.Level;

            case SteelSeriesProtocol.Arctis9: // [1]=AA и [2]=01 — на связи, [4]=уровень 0x64..0x9A, [5]=зарядка
                if (r.Length < 6 || r[1] is not (0xAA or 0x55)) return SteelSeriesReply.Unrelated;
                if (r[1] != 0xAA || r[2] != 0x01) return SteelSeriesReply.Offline;
                percent = Math.Clamp((r[4] - 0x64) * 100 / (0x9A - 0x64), 0, 100);
                isCharging = r[5] == 0x01;
                return SteelSeriesReply.Level;

            case SteelSeriesProtocol.NovaSteps:
            case SteelSeriesProtocol.NovaPercent: // [2]=3 — на связи, [3]=уровень, [4]: 0 нет наушников, 1 заряжается, 2 заряжены, 3 от батареи
                if (r.Length < 5 || r[1] != command) return SteelSeriesReply.Unrelated;
                if (r[2] != 0x03 || r[4] == 0) return SteelSeriesReply.Offline;
                int scale = protocol == SteelSeriesProtocol.NovaSteps ? 4 : 100;
                if (r[3] > scale) return SteelSeriesReply.NoLevel;
                percent = r[3] * 100 / scale;
                isCharging = r[4] == 1;
                return SteelSeriesReply.Level;

            case SteelSeriesProtocol.NovaPro: // [6]=уровень 0..8, [15]: 1 нет связи, 2 заряжается, 4 заряжены, 8 от батареи
                if (r.Length < 16 || r[0] != 0x06 || r[1] != command) return SteelSeriesReply.Unrelated;
                if (r[15] == 1) return SteelSeriesReply.Offline;
                if (r[6] > 8 || r[15] is not (2 or 4 or 8)) return SteelSeriesReply.NoLevel;
                percent = r[6] * 100 / 8;
                isCharging = r[15] == 2;
                return SteelSeriesReply.Level;

            default:
                return SteelSeriesReply.Unrelated;
        }
    }

    /// <summary>Байт батареи мышей SteelSeries: старший бит — зарядка, младшие 7 — ступень по 5 %, начиная с единицы.</summary>
    public static bool TryParseSteelSeriesBattery(ReadOnlySpan<byte> report, int offset, out int percent, out bool? isCharging)
    {
        percent = 0;
        isCharging = null;
        if (offset < 0 || report.Length <= offset) return false;
        byte raw = report[offset];
        int level = ((raw & 0x7F) - 1) * 5;
        if (level is < 0 or > 100) return false;
        percent = level;
        isCharging = (raw & 0x80) != 0;
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // 4. Corsair HID (VID_1B1C)
    // ---------------------------------------------------------------------------------------------

    private const byte BragiBatteryLevel = 0x0F;
    private const byte BragiBatteryStatus = 0x10;
    private const byte BragiPairedDevices = 0x36;

    private static List<WirelessBatteryInfo> CollectCorsair(List<HidNative.HidInterface> parts, CancellationToken ct)
    {
        var hi = SelectCorsairInterface(parts);
        if (hi == null) return new List<WirelessBatteryInfo>();
        using var pipe = NativePipe.Open(hi.Path);
        return pipe == null ? new List<WirelessBatteryInfo>() : ReadCorsairDevice(pipe, hi, CorsairDevices[hi.ProductId], ct);
    }

    internal static HidNative.HidInterface? SelectCorsairInterface(IEnumerable<HidNative.HidInterface> parts) => parts
        .Where(hi => hi.UsagePage == 0xFF42 && hi.OutputReportByteLength >= 64 && hi.InputReportByteLength >= 64)
        .OrderBy(hi => hi.Usage == 1 ? 0 : 1)
        .FirstOrDefault();

    internal static List<WirelessBatteryInfo> ReadCorsairDevice(IHidPipe pipe, HidNative.HidInterface hi, CorsairSpec spec, CancellationToken ct = default)
    {
        var result = new List<WirelessBatteryInfo>();
        byte[]? targets = spec.Targets;
        if (targets == null)
        {
            // Биты 1..7 — занятые слоты. Без ответа пробуем только первый: он есть у донгла с одним устройством.
            byte[]? paired = BragiGet(pipe, hi, spec.IsHeadset, 0x08, BragiPairedDevices);
            targets = paired != null && paired[3] == 0
                ? Enumerable.Range(1, 7).Where(slot => (paired[4] & (1 << slot)) != 0).Select(slot => (byte)(0x08 | slot)).ToArray()
                : CorsairBehindReceiver;
        }

        foreach (byte target in targets)
        {
            ct.ThrowIfCancellationRequested();
            var info = NewInfo(hi, CorsairTransport, spec.Name, "#slot" + (target & 0x07)) with { Detail = $"Bragi PID=0x{hi.ProductId:X4} target=0x{target:X2}" };

            byte[]? level = BragiGet(pipe, hi, spec.IsHeadset, target, BragiBatteryLevel);
            if (level == null || !TryParseCorsairBragiBattery(level, out int percent))
            {
                result.Add(info with { Status = level == null ? WirelessBatteryStatus.NotResponding : WirelessBatteryStatus.NoLevel });
                continue;
            }
            byte[]? status = BragiGet(pipe, hi, spec.IsHeadset, target, BragiBatteryStatus);
            result.Add(info with
            {
                Percent = percent,
                IsCharging = status != null && status[3] == 0 ? status[4] == 1 : null,
                Status = WirelessBatteryStatus.Ok,
            });
            // Запасные адреса нужны, только пока не ответил основной.
            if (spec.Targets != null) break;
        }
        return result;
    }

    /// <summary>
    /// Bragi GET. У мышей и клавиатур отчёты без номера: [1]=адрес, [2]=0x02, [3]=свойство; у гарнитур отчёт 0x02, а ответ — 0x01.
    /// Ответ в обоих случаях: [1]=номер слота, [2]=0x02, [3]=состояние, [4..]=значение LE.
    /// </summary>
    private static byte[]? BragiGet(IHidPipe pipe, HidNative.HidInterface hi, bool headset, byte target, byte property)
    {
        byte[] request = new byte[hi.OutputReportByteLength];
        request[0] = headset ? (byte)0x02 : (byte)0x00;
        request[1] = target;
        request[2] = 0x02;
        request[3] = property;
        byte replyId = headset ? (byte)0x01 : (byte)0x00;
        return Exchange(pipe, request, hi.InputReportByteLength, NextReplyTimeoutMs,
            r => r.Length >= 6 && r[0] == replyId && r[1] == (target & 0x07) && r[2] == 0x02);
    }

    /// <summary>Парсер Corsair Bragi GET_PROPERTY(0x0F) — возвращает уровень в промилле (0..1000 → 0..100%).</summary>
    public static bool TryParseCorsairBragiBattery(ReadOnlySpan<byte> report, out int percent)
    {
        percent = 0;
        if (report.Length < 6) return false;
        // Ответ: [0]=reportId, [1]=devId, [2]=0x02 (GetProp), [3]=0x00 (OK), [4..5]=LE uint16 (0..1000)
        if (report[2] != 0x02 || report[3] != 0x00) return false;
        int permille = report[4] | (report[5] << 8);
        if (permille is < 10 or > 1000) return false;
        percent = Math.Clamp((permille + 5) / 10, 1, 100);
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // 5. Sony DualSense / DualSense Edge / DualShock 4 (VID_054C)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Attack Shark X11/X6: слушаем interrupt-IN. Это единственный доступный способ получить заряд
    /// у 2,4 ГГц-донгла (команды записи не используются). Интерфейсы открываются один раз на сессию,
    /// поэтому редкое событие не теряется между тридцатисекундными опросами.
    /// </summary>
    private List<WirelessBatteryInfo> CollectAttackShark(List<HidNative.HidInterface> parts, CancellationToken ct)
    {
        var active = new List<(HidNative.HidInterface Info, AttackSharkBatteryWatcher Watcher)>();
        foreach (var hi in parts.Where(p => p.InputReportByteLength >= 5)
                     .OrderByDescending(p => p.UsagePage == 0xFF00).ThenBy(p => p.InputReportByteLength))
        {
            ct.ThrowIfCancellationRequested();
            var watcher = _attackSharkWatchers.GetOrAdd(hi.Path, p => new AttackSharkBatteryWatcher(p, hi.InputReportByteLength));
            watcher.EnsureStarted();
            active.Add((hi, watcher));
        }

        // Первое событие обычно приходит сразу после открытия; даём ему короткое окно,
        // а если мышь спит — просто не показываем выдуманный уровень до пробуждения.
        long deadline = Environment.TickCount64 + 320;
        while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested && !active.Any(a => a.Watcher.TryGet(out _, out _, out _)))
            Thread.Sleep(20);

        foreach (var (hi, watcher) in active)
        {
            if (!watcher.TryGet(out int percent, out bool? charging, out long reports)) continue;
            bool wireless = hi.ProductId == AttackSharkProtocol.WirelessPid;
            return new List<WirelessBatteryInfo>
            {
                new()
                {
                    DeviceId = string.IsNullOrWhiteSpace(hi.PhysicalId) ? hi.Path : hi.PhysicalId,
                    PhysicalId = hi.PhysicalId,
                    Name = AttackSharkProtocol.FriendlyName(hi.ProductId),
                    Percent = percent,
                    IsCharging = charging ?? (!wireless ? true : null),
                    Status = WirelessBatteryStatus.Ok,
                    Transport = AttackSharkTransport,
                    Detail = $"{(wireless ? "2.4 GHz" : "USB")} · rx {reports}",
                },
            };
        }
        return new List<WirelessBatteryInfo>();
    }

    private static List<WirelessBatteryInfo> CollectSony(List<HidNative.HidInterface> parts)
    {
        var result = new List<WirelessBatteryInfo>();
        var hi = parts.FirstOrDefault(p => p.InputReportByteLength >= 64);
        if (hi == null) return result;
        using var pipe = NativePipe.Open(hi.Path);
        if (pipe != null) result.Add(ReadSonyDevice(pipe, hi));
        return result;
    }

    /// <summary>Длина отчёта: USB — 64 байта, Bluetooth — 78 (DualSense) или 547 (DualShock 4).</summary>
    internal static bool IsSonyBluetooth(HidNative.HidInterface hi) => hi.InputReportByteLength > 64 || IsBluetoothPath(hi.Path);

    internal static WirelessBatteryInfo ReadSonyDevice(IHidPipe pipe, HidNative.HidInterface hi)
    {
        var (name, isDualSense) = SonyGamepadPids[hi.ProductId];
        bool bluetooth = IsSonyBluetooth(hi);
        var info = NewInfo(hi, SonyTransport, name) with { Status = WirelessBatteryStatus.NoLevel, Detail = bluetooth ? "Bluetooth HID report" : "USB HID report" };

        // По Bluetooth геймпад сначала шлёт упрощённый отчёт 0x01 без батареи (остаток буфера — нули); полный — 0x31 или 0x11.
        // Полный режим включает игра или Steam; сами его не включаем: он ломает геймпад в играх с DirectInput.
        byte reportId = !bluetooth ? (byte)0x01 : isDualSense ? (byte)0x31 : (byte)0x11;
        long deadline = Environment.TickCount64 + 90;
        byte[] buffer = new byte[hi.InputReportByteLength];
        while (true)
        {
            int left = (int)(deadline - Environment.TickCount64);
            if (left <= 0 || !pipe.Read(buffer, left, out int got)) return info;
            if (buffer[0] != reportId) continue;
            return TryParseSonyBatteryReport(buffer.AsSpan(0, got), isDualSense, bluetooth, out int percent, out bool charging)
                ? info with { Percent = percent, IsCharging = charging, Status = WirelessBatteryStatus.Ok }
                : info;
        }
    }

    /// <summary>
    /// Чистый парсер HID input report для DualSense (USB 0x01 / BT 0x31) и DualShock 4 (USB 0x01 / BT 0x11).
    /// Источник: Linux drivers/hid/hid-playstation.c (dualsense_parse_report, dualshock4_parse_report).
    /// </summary>
    public static bool TryParseSonyBatteryReport(ReadOnlySpan<byte> report, bool isDualSense, bool isBluetooth, out int percent, out bool isCharging)
    {
        percent = 0;
        isCharging = false;
        int idx = isDualSense ? (isBluetooth ? 54 : 53) : (isBluetooth ? 32 : 30);
        if (report.Length <= idx) return false;
        byte status = report[idx];
        int level = status & 0x0F;
        if (isDualSense)
        {
            int state = status >> 4; // 0=от батареи, 1=заряжается, 2=заряжен, A/B/F — напряжение, температура, сбой зарядки
            if (state == 2) { percent = 100; return true; }
            if (state > 2 || level > 10) return false;
            isCharging = state == 1;
        }
        else
        {
            bool cable = (status & 0x10) != 0;
            if (cable && level == 11) { percent = 100; return true; }
            if (level > 10) return false; // 14 — напряжение или температура, 15 — сбой зарядки
            isCharging = cable;
        }
        percent = Math.Min(level * 10 + 5, 100);
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // 6. Xbox Wireless Controller (native xinput1_4.dll)
    // ---------------------------------------------------------------------------------------------

    private static List<WirelessBatteryInfo> CollectXboxXInput(CancellationToken ct)
    {
        var result = new List<WirelessBatteryInfo>();
        for (uint idx = 0; idx < 4; idx++)
        {
            ct.ThrowIfCancellationRequested();
            if (!XInputNative.TryGetGamepadBattery(idx, out byte batteryType, out byte batteryLevel))
                continue;
            // BATTERY_TYPE_DISCONNECTED = 0, WIRED = 1, ALKALINE = 2, NIMH = 3
            if (batteryType is not (2 or 3)) continue;
            int pct = batteryLevel switch
            {
                0 => 5,   // EMPTY
                1 => 25,  // LOW
                2 => 65,  // MEDIUM
                3 => 100, // FULL
                _ => -1,
            };
            if (pct < 0) continue;
            result.Add(new WirelessBatteryInfo
            {
                DeviceId = $"xinput:gamepad:{idx}",
                Name = "Xbox Wireless Controller",
                Percent = pct,
                IsCharging = false,
                Status = WirelessBatteryStatus.Ok,
                Transport = XboxTransport,
                IsSupported = true,
                Detail = batteryType == 3 ? "NiMH" : "Alkaline",
            });
        }
        return result;
    }

    // ---------------------------------------------------------------------------------------------
    // 7. Bluetooth / BLE devices via PnP battery properties
    // ---------------------------------------------------------------------------------------------

    private static List<WirelessBatteryInfo> CollectBluetooth(CancellationToken ct)
    {
        var result = new List<WirelessBatteryInfo>();
        IntPtr set = PnP.SetupDiGetClassDevs(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, PnP.DIGCF_PRESENT | PnP.DIGCF_ALLCLASSES);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return result;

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
                    Transport = BluetoothTransport,
                    IsSupported = sawBatteryProperty,
                    Percent = hasLevel ? level : null,
                    IsCharging = null,
                    Status = hasLevel ? WirelessBatteryStatus.Ok : WirelessBatteryStatus.NoLevel,
                    Detail = hasLevel
                        ? "PnP battery property"
                        : sawBatteryProperty
                            ? "PnP battery property present but not in 1..100"
                            : "no PnP battery property",
                };

                result.Add(info);
            }
        }
        finally
        {
            PnP.SetupDiDestroyDeviceInfoList(set);
        }
        return result;
    }

    private static string GetBluetoothName(IntPtr set, ref PnP.SP_DEVINFO_DATA did, string instanceId)
    {
        foreach (uint property in new uint[] { 0x0C, 0x00 })
        {
            if (PnP.TryGetDeviceRegistryString(set, ref did, property, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value!.Trim();
        }
        int idx = instanceId.LastIndexOf('\\');
        return idx >= 0 ? instanceId.Substring(idx + 1) : instanceId;
    }

    // ---------------------------------------------------------------------------------------------
    // Native XInput / HID / SetupAPI interop
    // ---------------------------------------------------------------------------------------------

    private static class XInputNative
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_BATTERY_INFORMATION
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XINPUT_BATTERY_INFORMATION pBatteryInformation);

        public static bool TryGetGamepadBattery(uint userIndex, out byte batteryType, out byte batteryLevel)
        {
            batteryType = 0;
            batteryLevel = 0;
            try
            {
                if (XInputGetBatteryInformation(userIndex, 0x00, out var info) == 0)
                {
                    batteryType = info.BatteryType;
                    batteryLevel = info.BatteryLevel;
                    return true;
                }
            }
            catch { }
            return false;
        }
    }

    internal static class HidNative
    {
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1;
        private const uint FILE_SHARE_WRITE = 2;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;
        private const uint WAIT_OBJECT_0 = 0;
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
            /// <summary>Физическое устройство, которому принадлежит интерфейс (<see cref="PhysicalDeviceId"/>).</summary>
            public string PhysicalId = "";
            public ushort VendorId;
            public ushort ProductId;
            public ushort UsagePage;
            public ushort Usage;
            public string? Product;
            public int FeatureReportByteLength;
            public int InputReportByteLength;
            public int OutputReportByteLength;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, ref PnP.SP_DEVINFO_DATA deviceInfoData);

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

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(IntPtr hFile, IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        private static readonly Regex PathIds = new(@"vid[_&](?:[0-9a-f]{2,4})?([0-9a-f]{4})[_&]pid[_&]([0-9a-f]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>VID и PID из пути: USB — vid_1532&amp;pid_00c1, Bluetooth — vid&amp;0002054c_pid&amp;0ce6, BLE — vid&amp;02046d_pid&amp;b034.</summary>
        internal static bool TryParseIds(string path, out ushort vendorId, out ushort productId)
        {
            var match = PathIds.Match(path);
            vendorId = match.Success ? Convert.ToUInt16(match.Groups[1].Value, 16) : (ushort)0;
            productId = match.Success ? Convert.ToUInt16(match.Groups[2].Value, 16) : (ushort)0;
            return match.Success;
        }

        /// <summary>Подключённые HID-интерфейсы по данным PnP; сами устройства при этом не открываются.</summary>
        public static List<HidInterface> EnumerateInterfaces()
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
                        var node = new PnP.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<PnP.SP_DEVINFO_DATA>() };
                        if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref did, detail, 2048, out _, ref node)) continue;

                        string? path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        if (string.IsNullOrEmpty(path) || !TryParseIds(path, out ushort vendorId, out ushort productId)) continue;

                        result.Add(new HidInterface
                        {
                            Path = path,
                            PhysicalId = PhysicalDeviceId(PnP.Ancestors(node.DevInst), fallback: $"HID\\VID_{vendorId:X4}&PID_{productId:X4}"),
                            VendorId = vendorId,
                            ProductId = productId,
                        });
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(devInfo); }
            return result;
        }

        /// <summary>Дочитывает имя, usage и длины отчётов; false — интерфейс не открылся или это другое устройство.</summary>
        public static bool ReadCapabilities(HidInterface hi)
        {
            if (!OpenZeroAccess(hi.Path, out IntPtr handle)) return false;
            try
            {
                var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(handle, ref attrs) || attrs.VendorID != hi.VendorId || attrs.ProductID != hi.ProductId) return false;

                var sb = new StringBuilder(256);
                if (HidD_GetProductString(handle, sb, sb.Capacity)) hi.Product = sb.ToString();

                if (!HidD_GetPreparsedData(handle, out IntPtr preparsed)) return false;
                try
                {
                    var caps = new HIDP_CAPS { Reserved = new ushort[17] };
                    if (HidP_GetCaps(preparsed, ref caps) != 0x00110000) return false;
                    hi.UsagePage = caps.UsagePage;
                    hi.Usage = caps.Usage;
                    hi.FeatureReportByteLength = caps.FeatureReportByteLength;
                    hi.InputReportByteLength = caps.InputReportByteLength;
                    hi.OutputReportByteLength = caps.OutputReportByteLength;
                    return true;
                }
                finally { HidD_FreePreparsedData(preparsed); }
            }
            finally { CloseHandle(handle); }
        }

        private static bool OpenZeroAccess(string path, out IntPtr handle)
        {
            handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            return handle != InvalidHandleValue;
        }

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

        public static bool OpenOverlapped(string path, out IntPtr handle)
        {
            handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (handle != InvalidHandleValue) return true;
            handle = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            return handle != InvalidHandleValue;
        }

        private static IntPtr AllocZeroOverlapped(IntPtr eventHandle)
        {
            int size = Marshal.SizeOf<NativeOverlapped>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i++) Marshal.WriteByte(ptr, i, 0);
            var ov = new NativeOverlapped { EventHandle = eventHandle };
            Marshal.StructureToPtr(ov, ptr, false);
            return ptr;
        }

        public static bool WriteWithTimeout(IntPtr handle, byte[] buffer, int timeoutMs)
        {
            if (buffer == null || buffer.Length == 0) return false;
            IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
            if (ev == IntPtr.Zero) return false;
            IntPtr ovPtr = IntPtr.Zero;
            GCHandle pin = default;
            try
            {
                pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                ovPtr = AllocZeroOverlapped(ev);
                bool ok = WriteFile(handle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out _, ovPtr);
                if (!ok)
                {
                    if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                    if (WaitForSingleObject(ev, (uint)Math.Max(10, timeoutMs)) != WAIT_OBJECT_0)
                    {
                        CancelIoEx(handle, ovPtr);
                        // Обязательно дожидаемся завершения отменённого IRP, иначе ядро запишет в освобождённую память.
                        GetOverlappedResult(handle, ovPtr, out _, bWait: true);
                        return false;
                    }
                    return GetOverlappedResult(handle, ovPtr, out _, bWait: true);
                }
                return true;
            }
            finally
            {
                if (ovPtr != IntPtr.Zero) Marshal.FreeHGlobal(ovPtr);
                if (pin.IsAllocated) pin.Free();
                CloseHandle(ev);
            }
        }

        public static bool ReadWithTimeout(IntPtr handle, byte[] buffer, int timeoutMs, out int bytesRead)
        {
            bytesRead = 0;
            if (buffer == null || buffer.Length == 0) return false;
            IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
            if (ev == IntPtr.Zero) return false;
            IntPtr ovPtr = IntPtr.Zero;
            GCHandle pin = default;
            try
            {
                pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                ovPtr = AllocZeroOverlapped(ev);
                bool ok = ReadFile(handle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out uint got, ovPtr);
                if (!ok)
                {
                    if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                    if (WaitForSingleObject(ev, (uint)Math.Max(10, timeoutMs)) != WAIT_OBJECT_0)
                    {
                        CancelIoEx(handle, ovPtr);
                        // Обязательно дожидаемся завершения отменённого IRP до unpin/free.
                        GetOverlappedResult(handle, ovPtr, out _, bWait: true);
                        return false;
                    }
                    if (!GetOverlappedResult(handle, ovPtr, out got, bWait: true)) return false;
                }
                bytesRead = (int)got;
                return bytesRead > 0;
            }
            finally
            {
                if (ovPtr != IntPtr.Zero) Marshal.FreeHGlobal(ovPtr);
                if (pin.IsAllocated) pin.Free();
                CloseHandle(ev);
            }
        }

        public static void Close(IntPtr handle) { if (handle != InvalidHandleValue) CloseHandle(handle); }
        public static bool SetFeature(IntPtr handle, byte[] buffer, int length) => HidD_SetFeature(handle, buffer, length);
        public static bool GetFeature(IntPtr handle, byte[] buffer, int length) => HidD_GetFeature(handle, buffer, length);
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

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Parent(out uint parentDevInst, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_ID(uint devInst, StringBuilder buffer, int bufferLength, uint flags);

        /// <summary>Идентификаторы родительских узлов, от ближайшего к корню.</summary>
        public static IEnumerable<string> Ancestors(uint devInst)
        {
            while (CM_Get_Parent(out uint parent, devInst, 0) == 0)
            {
                var id = new StringBuilder(256);
                if (CM_Get_Device_ID(parent, id, id.Capacity, 0) == 0) yield return id.ToString();
                devInst = parent;
            }
        }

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
