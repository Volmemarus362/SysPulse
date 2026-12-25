using System.IO.Pipes;
using System.Text;
using PulseEye;
using PulseEye.Services;
using Hid = PulseEye.Services.WirelessBatteryService;
using Interface = PulseEye.Services.WirelessBatteryService.HidNative.HidInterface;
using Proto = PulseEye.Services.WirelessBatteryService.SteelSeriesProtocol;
using Reply = PulseEye.Services.WirelessBatteryService.SteelSeriesReply;

internal static class HidTests
{
    public static void Run()
    {
        T.Run(Tables);
        T.Run(Grouping);
        T.Run(LogitechParser);
        T.Run(LogitechExchange);
        T.Run(Razer);
        T.Run(SteelSeriesParser);
        T.Run(SteelSeriesExchange);
        T.Run(Corsair);
        T.Run(Sony);
        T.Run(Merging);
        T.Run(HangingDevice);
        T.Run(StaleValues);
        T.Run(OverlappedTimeouts);
    }

    /// <summary>Устройство без железа: на каждый отправленный отчёт отвечает заданным списком входящих отчётов.</summary>
    private sealed class FakePipe : Hid.IHidPipe
    {
        private readonly Func<byte[], IEnumerable<byte[]>> _answer;
        private readonly Queue<byte[]> _inbox = new();
        public readonly List<byte[]> Sent = new();

        public FakePipe(Func<byte[], IEnumerable<byte[]>> answer) => _answer = answer;

        public bool Write(byte[] report, int timeoutMs)
        {
            Sent.Add((byte[])report.Clone());
            foreach (byte[] reply in _answer(report)) _inbox.Enqueue(reply);
            return true;
        }

        public bool Read(byte[] buffer, int timeoutMs, out int got)
        {
            got = 0;
            if (!_inbox.TryDequeue(out byte[]? reply)) return false;
            Array.Clear(buffer);
            reply.CopyTo(buffer, 0);
            got = buffer.Length;
            return true;
        }

        public bool SetFeature(byte[] report) => Write(report, 0);
        public bool GetFeature(byte[] report) => Read(report, 0, out _);
    }

    private static readonly IEnumerable<byte[]> Silence = Array.Empty<byte[]>();
    private static byte[][] One(params byte[] report) => new[] { report };

    private static Interface Device(ushort vendor, ushort product, string path = "path", string physical = "device", string? name = null,
        ushort usagePage = 0xFF00, ushort usage = 1, int input = 64, int output = 65, int feature = 0) => new()
    {
        VendorId = vendor, ProductId = product, Path = path, PhysicalId = physical, Product = name,
        UsagePage = usagePage, Usage = usage, InputReportByteLength = input, OutputReportByteLength = output, FeatureReportByteLength = feature,
    };

    private static void Tables()
    {
        // Повтор PID в таблице — исключение при её создании, поэтому достаточно обратиться к каждой.
        T.Check(Hid.RazerDevices.Count > 70 && Hid.SteelSeriesDevices.Count > 35 && Hid.CorsairDevices.Count > 20, "HID tables have no duplicate PIDs");

        (ushort Vendor, ushort[] Products)[] wired =
        {
            (0x1532, new ushort[] { 0x0078, 0x0084, 0x0099, 0x00A3, 0x00AE, 0x00B2, 0x00CB, 0x0528, 0x0532, 0x0546, 0x0555 }),
            (0x046D, new ushort[] { 0xC07D, 0xC07E, 0xC08B, 0xC08E, 0xC092, 0xC332, 0xC336, 0xC339, 0xC33C, 0xC33F, 0xC341, 0xC544 }),
            (0x1038, new ushort[] { 0x1824, 0x184C, 0x1836, 0x182E, 0x182A, 0x1856, 0x1850 }),
            (0x1B1C, new ushort[] { 0x1B6B, 0x1B74, 0x1B79, 0x1B7A, 0x1B8F, 0x1BA8, 0x1BAA, 0x0A6C }),
        };
        foreach (var (vendor, products) in wired)
        {
            var known = products.Where(p => Hid.IsKnownDevice(Device(vendor, p, name: "Wireless Receiver"))).Select(p => p.ToString("X4"));
            T.Check(!known.Any(), $"wired and unidentified devices of vendor {vendor:X4} are never queried ({string.Join(" ", known)})");
        }

        T.Check(Hid.RazerDevices[0x009F].Name == "Razer Viper Mini Signature Edition" && Hid.RazerDevices[0x00B4].Name == "Razer Naga V2 HyperSpeed"
            && Hid.RazerDevices[0x00B0].Name == "Razer Cobra Pro" && Hid.RazerDevices[0x00C5].Name == "Razer DeathAdder V3 HyperSpeed"
            && Hid.RazerDevices[0x0271].TransactionId == 0x9F && Hid.RazerDevices[0x025C].TransactionId == 0x9F, "Razer wireless receivers have their own PIDs");
        T.Check(Hid.SteelSeriesDevices.Values.Where(d => d.Protocol == Proto.Mouse).All(d => d.Command == (d.Name.EndsWith("(Wired)") ? 0x92 : 0xD2)),
            "SteelSeries mice: 0x92 on cable, 0xD2 through the receiver");
        T.Check(WirelessBatteryInfo.ClassifyDeviceKind("Corsair K57 RGB Wireless") == "keyboard" && WirelessBatteryInfo.ClassifyDeviceKind("Razer Joro") == "keyboard",
            "K57 and Joro are keyboards");
    }

    private static void Grouping()
    {
        bool usb = Hid.HidNative.TryParseIds(@"\\?\hid#vid_1532&pid_00c1&mi_00&col05#8&1&0&0004#{4d1e55b2-f16f-11cf-88cb-001111000030}", out ushort v, out ushort p) && v == 0x1532 && p == 0x00C1;
        bool classic = Hid.HidNative.TryParseIds(@"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#8&1&0&0000#{4d1e55b2}", out v, out p) && v == 0x054C && p == 0x0CE6;
        bool ble = Hid.HidNative.TryParseIds(@"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b034_rev&0012_a1b2c3d4e5f6&col02#9&1&0&0001#{4d1e55b2}", out v, out p) && v == 0x046D && p == 0xB034;
        T.Check(usb && classic && ble && !Hid.HidNative.TryParseIds(@"\\?\hid#converteddevice&col01#5&1&0&0000#{4d1e55b2}", out _, out _), "VID and PID are read from USB, Bluetooth and BLE paths");

        string Physical(params string[] chain) => Hid.PhysicalDeviceId(chain, "fallback");
        T.Check(Physical(@"USB\VID_1532&PID_00C1&MI_01\7&1&0&0001", @"USB\VID_1532&PID_00C1\6&A&0&3", @"USB\ROOT_HUB30\4&1") == @"USB\VID_1532&PID_00C1\6&A&0&3"
            && Physical(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\7&1&0&A1B2C3D4E5F6_C00000000", @"BTHENUM\DEV_A1B2C3D4E5F6\7&1").Contains("A1B2C3D4E5F6")
            && Physical(@"ROOT\VHID\0000") == "fallback", "HID interface belongs to the USB device or the Bluetooth node");

        var groups = Hid.GroupByDevice(new[]
        {
            Device(0x1532, 0x00C1, "a1", "USB-A"), Device(0x1532, 0x00C1, "a2", "USB-A"),
            Device(0x1532, 0x00C1, "b1", "USB-B"), Device(0x1B1C, 0x1B6B, "k", "USB-K"),
        });
        T.Check(groups.Count == 2 && groups[0].Count() == 2 && groups[1].Single().Path == "b1", "two identical receivers are two devices");

        var shortReports = Device(0x046D, 0xC547, "short", input: 7, output: 7);
        var longReports = Device(0x046D, 0xC547, "long", input: 20, output: 20);
        T.Check(Hid.SelectHidppInterface(new[] { shortReports, longReports })?.Path == "long" && Hid.SelectHidppInterface(new[] { shortReports })?.Path == "short",
            "one HID++ interface per receiver, the long one first");
        T.Check(Hid.LogitechSlots(longReports).Length == 6 && Hid.LogitechSlots(Device(0x046D, 0xC094)).SequenceEqual(new byte[] { 0xFF })
            && Hid.LogitechSlots(Device(0x046D, 0xB034, @"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b034")).SequenceEqual(new byte[] { 0xFF })
            && Hid.LogitechSlots(Device(0x046D, 0xB034)).Length == 0, "HID++ device numbers: receiver slots, cable, Bluetooth");
    }

    private static string Logitech(ushort feature, params byte[] payload) =>
        !Hid.ParseLogitechBattery(feature, payload, out int? percent, out bool charging) ? "none" : $"{percent?.ToString() ?? "?"}{(charging ? "+" : "")}";

    private static void LogitechParser()
    {
        void Same(string actual, string expected, string name) => T.Check(actual == expected, $"{name} (got {actual})");

        Same(Logitech(0x1004, 78, 4, 0), "78", "HID++ 0x1004 discharging");
        Same(Logitech(0x1004, 78, 4, 2), "78+", "HID++ 0x1004 slow charging");
        Same(Logitech(0x1004, 100, 8, 3), "100", "HID++ 0x1004 full is not charging");
        Same(Logitech(0x1004, 60, 4, 4), "60", "HID++ 0x1004 charge error is not charging");
        Same(Logitech(0x1004, 0, 2, 0), "20", "HID++ 0x1004 level step without percent");
        Same(Logitech(0x1004, 0, 0, 0), "none", "HID++ 0x1004 without any level");

        Same(Logitech(0x1000, 0, 0, 1), "?+", "HID++ 0x1000 charging, level unknown");
        Same(Logitech(0x1000, 0, 0, 3), "100", "HID++ 0x1000 full");
        Same(Logitech(0x1000, 50, 0, 4), "50+", "HID++ 0x1000 slow recharge");
        Same(Logitech(0x1000, 0, 0, 0), "none", "HID++ 0x1000 unknown level on battery");
        Same(Logitech(0x1000, 50, 0, 5) + Logitech(0x1000, 50, 0, 6) + Logitech(0x1000, 50, 0, 7), "nonenonenone", "HID++ 0x1000 battery faults have no level");

        Same(Logitech(0x1001, 0x0E, 0x57, 0x00), "10", "HID++ 0x1001 3671 mV");
        Same(Logitech(0x1001, 0x0F, 0x8C, 0x80), "79+", "HID++ 0x1001 charging");
        Same(Logitech(0x1001, 0x10, 0x5A, 0x81), "100", "HID++ 0x1001 full is not charging");
        Same(Logitech(0x1001, 0x0F, 0x8C, 0x82), "79", "HID++ 0x1001 external power without charging");
        Same(Logitech(0x1001, 0x0F, 0x8C, 0x87), "none", "HID++ 0x1001 unknown charge state");
        T.Check(Hid.VoltageMvToPercent(3646) == 5 && Hid.VoltageMvToPercent(3579) == 2 && Hid.VoltageMvToPercent(3400) == 0 && Hid.VoltageMvToPercent(4200) == 100, "voltage curve near empty and full");
        T.Check(!Hid.TryParseLogitechHidppBattery(0x1000, new byte[] { 0, 0, 1 }, out _, out bool charging) && charging, "public parser reports no level when only charging is known");
    }

    /// <summary>Мышь HID++: таблица фич (индекс = номер в списке + 1), имя и ответ батареи.</summary>
    private static IEnumerable<byte[]> HidppMouse(byte[] request, ushort[] features, string name, byte[] battery)
    {
        byte[] Answer(params byte[] payload) => request[..4].Concat(payload).ToArray();
        if (request[2] == 0x00)
        {
            int index = Array.IndexOf(features, (ushort)((request[4] << 8) | request[5]));
            return new[] { Answer((byte)(index + 1)) };
        }
        ushort feature = features[request[2] - 1];
        byte function = (byte)(request[3] >> 4);
        if (feature == 0x0005)
            return new[] { function == 0 ? Answer((byte)name.Length) : Answer(Encoding.UTF8.GetBytes(name).Skip(request[4]).Take(16).ToArray()) };
        // Функция 0 у 0x1004 — возможности, а не заряд: 0F 03 похоже на «15 %».
        return new[] { feature == 0x1004 && function == 0 ? Answer(0x0F, 0x03, 0x00) : Answer(battery) };
    }

    private static void LogitechExchange()
    {
        var hi = Device(0x046D, 0xC547, "rx", input: 20, output: 20, name: "USB Receiver");
        DateTime now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        ushort[] unified = { 0x0005, 0x1004 };
        ushort[] status = { 0x0005, 0x1000 };

        var slot = new Hid.LogitechSlot();
        var pipe = new FakePipe(r => HidppMouse(r, unified, "PRO X SUPERLIGHT 2", new byte[] { 78, 4, 0 }));
        var info = Hid.ReadLogitechSlot(pipe, hi, 1, slot, now);
        T.Check(info is { Percent: 78, IsCharging: false, Name: "PRO X SUPERLIGHT 2", DeviceId: "rx#slot1" }, "HID++ slot: level and name");
        T.Check(pipe.Sent.All(r => r.Length == 20 && r[0] == 0x11 && r[1] == 1 && (r[3] & 0x0F) is 0x08 or 0x09 or 0x0C or 0x0E)
            && pipe.Sent.Zip(pipe.Sent.Skip(1)).All(x => (x.First[3] & 0x0F) != (x.Second[3] & 0x0F)), "HID++ software id changes with every request");

        // Мышь отвечает на каждый запрос только после следующего: опоздавший ответ о 0x1004 не должен сойти за ответ о 0x1000.
        IEnumerable<byte[]> late = Silence;
        var latePipe = new FakePipe(r =>
        {
            var previous = late;
            late = HidppMouse(r, unified, "Mouse", new byte[] { 78, 4, 0 }).ToArray();
            return previous;
        });
        var lateSlot = new Hid.LogitechSlot { Name = "Mouse", NameReadUtc = now };
        var lateFirst = Hid.ReadLogitechSlot(latePipe, hi, 1, lateSlot, now);
        var lateSecond = Hid.ReadLogitechSlot(latePipe, hi, 1, lateSlot, now);
        T.Check(lateFirst is { ReportsLevel: false } && lateSecond is { ReportsLevel: false } && latePipe.Sent.Count == 2, "late HID++ replies are not taken for the current request");

        byte[] request = Array.Empty<byte>();
        var foreignError = new FakePipe(r =>
        {
            request = r;
            return new[] { new byte[] { 0x11, 1, 0xFF, 0x05, 0x1D, 0x02, 0 }, new byte[] { 0x11, 1, 0x00, 0x0D, 7, 0, 0 }, new byte[] { 0x11, 2, r[2], r[3], 9, 0, 0 }, new byte[] { 0x11, 1, r[2], r[3], 5, 0, 0 } };
        });
        T.Check(Hid.HidppExchange(foreignError, 20, 1, 0, 0, 0x10, 0x04, 100, out var response) == Hid.HidppResult.Reply && response[4] == 5, "replies and errors for other programs and slots are skipped");
        var ownError = new FakePipe(r => One(0x11, 1, 0xFF, r[2], r[3], 0x02, 0));
        T.Check(Hid.HidppExchange(ownError, 20, 1, 0, 0, 0x10, 0x04, 100, out _) == Hid.HidppResult.Error, "error for this request is recognised");

        // Пустой слот: один запрос, затем пауза; известная мышь — «спит» и опрашивается каждый раз.
        var silent = new FakePipe(_ => Silence);
        var empty = new Hid.LogitechSlot();
        bool nothing = Hid.ReadLogitechSlot(silent, hi, 2, empty, now) == null && Hid.ReadLogitechSlot(silent, hi, 2, empty, now.AddSeconds(30)) == null;
        T.Check(nothing && silent.Sent.Count == 1, "empty slot costs one request and is then left alone");
        Hid.ReadLogitechSlot(silent, hi, 2, empty, now.AddMinutes(3));
        T.Check(silent.Sent.Count == 2, "empty slot is probed again later");
        T.Check(Hid.ReadLogitechSlot(silent, hi, 1, slot, now) is { Status: WirelessBatteryStatus.Sleeping, ReportsLevel: false, Name: "PRO X SUPERLIGHT 2" }, "known mouse without a reply is asleep");

        // 0x1000 при зарядке сообщает уровень 0 — показываем последний известный, но только того же устройства.
        var charging = new Hid.LogitechSlot();
        FakePipe Battery(string name, params byte[] battery) => new(r => HidppMouse(r, status, name, battery));
        var unknown = Hid.ReadLogitechSlot(Battery("G603", 0, 0, 1), hi, 1, charging, now);
        T.Check(unknown is { Percent: null, IsCharging: true, Status: WirelessBatteryStatus.NoLevel }, "charging with an unknown level gives no percent");
        Hid.ReadLogitechSlot(Battery("G603", 12, 5, 0), hi, 1, charging, now);
        T.Check(Hid.ReadLogitechSlot(Battery("G603", 0, 0, 1), hi, 1, charging, now) is { Percent: 12, IsCharging: true }, "charging keeps the last known level");
        T.Check(Hid.ReadLogitechSlot(Battery("G305", 0, 0, 1), hi, 1, charging, now) is { Percent: null, Name: "G305" }, "another device in the slot does not inherit the level");
    }

    private static byte[] RazerReply(byte[] request, byte status, byte value, byte? command = null)
    {
        var r = (byte[])request.Clone();
        r[1] = status;
        r[8] = command ?? request[8];
        r[10] = value;
        byte crc = 0;
        for (int i = 3; i <= 88; i++) crc ^= r[i];
        r[89] = crc;
        return r;
    }

    private static void Razer()
    {
        var hi = Device(0x1532, 0x00C1, feature: 91);
        var spec = new Hid.RazerSpec("Razer Test", 0x9F, WaitMs: 0);

        var charging = new FakePipe(r => One(RazerReply(r, 0x02, r[8] == 0x80 ? (byte)191 : (byte)1)));
        var info = Hid.ReadRazerDevice(charging, hi, spec);
        T.Check(info is { Percent: 75, IsCharging: true, Name: "Razer Test" } && charging.Sent.Count == 2 && charging.Sent.All(r => r.Length == 91 && r[2] == 0x9F && r[7] == 0x07),
            "Razer level and charging with the documented transaction id");

        // Сначала прошлый отчёт и «ещё занято», потом ответ: запрос при этом не повторяется.
        var slow = new FakePipe(r => new[] { RazerReply(r, 0x02, 1, command: 0x84), RazerReply(r, 0x01, 0), RazerReply(r, 0x02, 255) });
        T.Check(Hid.ReadRazerDevice(slow, hi, spec with { ReportsCharging = false }) is { Percent: 100, IsCharging: null } && slow.Sent.Count == 1,
            "Razer: slow reply is awaited, not requested again; battery models get no charging query");

        T.Check(Hid.ReadRazerDevice(new FakePipe(r => One(RazerReply(r, 0x02, 0))), hi, spec) is { ReportsLevel: false, Status: WirelessBatteryStatus.Sleeping }, "Razer raw level 0 is asleep, not 0 %");
        var off = new FakePipe(r => One(RazerReply(r, 0x04, 0)));
        T.Check(Hid.ReadRazerDevice(off, hi, spec) is { ReportsLevel: false, Status: WirelessBatteryStatus.Sleeping } && off.Sent.Count == 1, "Razer receiver without a mouse is asked once");
        T.Check(Hid.ReadRazerDevice(new FakePipe(r => One(RazerReply(r, 0x05, 200))), hi, spec) is { ReportsLevel: false, Status: WirelessBatteryStatus.NotResponding }, "Razer unsupported command gives no level");
        var broken = new FakePipe(r => { var reply = RazerReply(r, 0x02, 200); reply[89] ^= 1; return One(reply); });
        T.Check(!Hid.ReadRazerDevice(broken, hi, spec).ReportsLevel, "Razer reply with a wrong checksum is ignored");
        var other = new FakePipe(r => r[2] == 0x3F ? One(RazerReply(r, 0x02, 128)) : Silence);
        T.Check(Hid.ReadRazerDevice(other, hi, spec) is { Percent: 50 }, "Razer: other transaction ids are tried only without any reply");
    }

    private static string SteelSeries(Proto protocol, byte command, params byte[] report)
    {
        var reply = Hid.ParseSteelSeriesReply(protocol, command, report, out int percent, out bool? charging);
        return reply == Reply.Level ? percent + (charging == true ? "+" : charging == null ? "?" : "") : reply.ToString();
    }

    private static void SteelSeriesParser()
    {
        void Same(string actual, string expected, string name) => T.Check(actual == expected, $"SteelSeries {name} (got {actual})");

        Same(SteelSeries(Proto.Mouse, 0xD2, 0x00, 0xD2, 0x0E, 0x00), "65", "Aerox through the receiver");
        Same(SteelSeries(Proto.Mouse, 0x92, 0x00, 0x92, 0x95, 0x00), "100+", "Aerox on cable, full step while charging");
        Same(SteelSeries(Proto.Mouse, 0xD2, 0x00, 0x40, 0xFF, 0x00), "Offline", "mouse switched off");
        Same(SteelSeries(Proto.Mouse, 0xD2, 0x00, 0xD2, 0x00, 0x00), "NoLevel", "mouse level byte 0");
        Same(SteelSeries(Proto.Mouse, 0xD2, 0x00, 0xD2, 0x40, 0x00), "NoLevel", "mouse level outside the scale");
        Same(SteelSeries(Proto.Mouse, 0xD2, 0x00, 0x51, 0x0E, 0x00), "Unrelated", "mouse reply to another command");
        T.Check(!Hid.TryParseSteelSeriesBattery(new byte[] { 0, 0xD2, 0xFF }, 2, out _, out _), "SteelSeries 0xFF is not 630 %");

        Same(SteelSeries(Proto.Rival3, 0xAA, 0x00, 83, 0, 0, 0, 0), "83", "Rival 3 Wireless");
        Same(SteelSeries(Proto.Rival3, 0xAA, 0x00, 83, 0, 1, 0, 0), "83+", "Rival 3 Wireless charging");
        Same(SteelSeries(Proto.Rival3, 0xAA, 0x00, 0x04, 0x01, 0, 0, 0) + SteelSeries(Proto.Rival3, 0xAA, 0x00, 83, 0, 0, 0, 7), "UnrelatedUnrelated", "Rival 3 other reports");

        Same(SteelSeries(Proto.Arctis7, 0x18, 0x06, 0x18, 66, 0), "66?", "Arctis 7");
        Same(SteelSeries(Proto.Arctis7, 0x18, 0x06, 0x18, 104, 0), "100?", "Arctis 7 over-reported level");
        Same(SteelSeries(Proto.Arctis7, 0x14, 0x06, 0x14, 0x01, 0), "Offline", "Arctis 7 headset off");

        Same(SteelSeries(Proto.Arctis9, 0x20, 0x00, 0xAA, 0x01, 0, 0x7F, 0, 0), "50", "Arctis 9");
        Same(SteelSeries(Proto.Arctis9, 0x20, 0x00, 0xAA, 0x01, 0, 0x9A, 1, 0), "100+", "Arctis 9 charging");
        Same(SteelSeries(Proto.Arctis9, 0x20, 0x00, 0x55, 0, 0, 0x7F, 0, 0) + SteelSeries(Proto.Arctis9, 0x20, 0x00, 0xAA, 0x03, 0, 0x7F, 0, 0), "OfflineOffline", "Arctis 9 headset off");

        Same(SteelSeries(Proto.NovaSteps, 0xB0, 0x00, 0xB0, 0x03, 0x03, 0x03, 0), "75", "Arctis Nova 7 steps");
        Same(SteelSeries(Proto.NovaSteps, 0xB0, 0x00, 0xB0, 0x03, 0x02, 0x01, 0), "50+", "Arctis Nova 7 charging");
        Same(SteelSeries(Proto.NovaSteps, 0xB0, 0x00, 0xB0, 0x03, 0x04, 0x02, 0), "100", "Arctis Nova 7 charged on cable is not charging");
        Same(SteelSeries(Proto.NovaSteps, 0xB0, 0x00, 0xB0, 0x01, 0x03, 0x00, 0), "Offline", "Arctis Nova 7 headset off");
        Same(SteelSeries(Proto.NovaSteps, 0xB0, 0x00, 0xB0, 0x03, 0x4B, 0x03, 0), "NoLevel", "Arctis Nova 7 level outside the scale");
        Same(SteelSeries(Proto.NovaSteps, 0xB0, 0x00, 0x45, 0x03, 0x03, 0x03, 0), "Unrelated", "Arctis Nova 7 chat mix event");
        Same(SteelSeries(Proto.NovaPercent, 0xB0, 0x00, 0xB0, 0x03, 0x4B, 0x03, 0), "75", "Arctis Nova 7 Gen 2 percent");

        byte[] Pro(byte level, byte state) { var r = new byte[64]; r[0] = 0x06; r[1] = 0xB0; r[6] = level; r[15] = state; return r; }
        Same(SteelSeries(Proto.NovaPro, 0xB0, Pro(6, 8)), "75", "Nova Pro Wireless");
        Same(SteelSeries(Proto.NovaPro, 0xB0, Pro(4, 2)), "50+", "Nova Pro Wireless charging");
        Same(SteelSeries(Proto.NovaPro, 0xB0, Pro(8, 4)), "100", "Nova Pro Wireless charged");
        Same(SteelSeries(Proto.NovaPro, 0xB0, Pro(6, 1)), "Offline", "Nova Pro Wireless headset off");
        Same(SteelSeries(Proto.NovaPro, 0xB0, Pro(9, 8)) + SteelSeries(Proto.NovaPro, 0xB0, Pro(6, 0)), "NoLevelNoLevel", "Nova Pro Wireless unknown values");
    }

    private static void SteelSeriesExchange()
    {
        (WirelessBatteryInfo Info, List<byte[]> Sent) Ask(ushort pid, Func<byte[], IEnumerable<byte[]>> answer)
        {
            var pipe = new FakePipe(answer);
            return (Hid.ReadSteelSeriesDevice(pipe, Device(0x1038, pid), Hid.SteelSeriesDevices[pid]), pipe.Sent);
        }
        bool Starts(byte[] report, params byte[] prefix) => report.AsSpan().StartsWith(prefix) && report.Length == 65;

        var (mouse, mouseSent) = Ask(0x1838, r => new[] { new byte[] { 0, 0x51, 0x0E }, new byte[] { 0, r[1], 0x0E } });
        T.Check(mouse is { Percent: 65, IsCharging: false } && Starts(mouseSent.Single(), 0x00, 0xD2, 0x00), "Aerox 3 receiver request and reply");

        var (arctis9, arctis9Sent) = Ask(0x12C2, _ => One(0x00, 0xAA, 0x01, 0, 0x7F, 0));
        T.Check(arctis9.Percent == 50 && Starts(arctis9Sent.Single(), 0x00, 0x20, 0x00), "Arctis 9 gets the status request, not set-sidetone");
        T.Check(Hid.SteelSeriesDevices.Where(d => d.Value.Protocol != Proto.Arctis7 && d.Value.Protocol != Proto.NovaPro)
            .All(d => Ask(d.Key, _ => Silence).Sent.All(r => r[0] == 0x00 && r[1] != 0x06)), "command 0x06 is never sent as a SteelSeries payload");

        var (on, onSent) = Ask(0x12AD, r => One(0x06, r[1], r[1] == 0x14 ? (byte)0x03 : (byte)66));
        T.Check(on.Percent == 66 && onSent.Count == 2 && Starts(onSent[0], 0x06, 0x14) && Starts(onSent[1], 0x06, 0x18), "Arctis 7: connection first, then level");
        var (off, offSent) = Ask(0x12AD, r => One(0x06, r[1], 0x01));
        T.Check(off is { ReportsLevel: false, Status: WirelessBatteryStatus.Sleeping } && offSent.Count == 1, "Arctis 7 headset off: the stored level is not requested");
        T.Check(Ask(0x1830, _ => Silence).Info is { ReportsLevel: false, Status: WirelessBatteryStatus.NotResponding }, "Rival 3 Wireless asleep");

        T.Check(Hid.IsSteelSeriesInterface(Device(0x1038, 0x1838, @"\\?\hid#vid_1038&pid_1838&mi_03#8", usagePage: 0xFFC0), Proto.Mouse)
            && !Hid.IsSteelSeriesInterface(Device(0x1038, 0x1838, @"\\?\hid#vid_1038&pid_1838&mi_01#8", usagePage: 0xFFC0), Proto.Mouse)
            && !Hid.IsSteelSeriesInterface(Device(0x1038, 0x1838, @"\\?\hid#vid_1038&pid_1838&mi_03#8", usagePage: 0x0001), Proto.Mouse)
            && Hid.IsSteelSeriesInterface(Device(0x1038, 0x12AD, @"\\?\hid#vid_1038&pid_12ad&mi_05&col03#8", usagePage: 0xFF43, usage: 0x0202), Proto.Arctis7)
            && !Hid.IsSteelSeriesInterface(Device(0x1038, 0x12AD, @"\\?\hid#vid_1038&pid_12ad&mi_05&col02#8", usagePage: 0xFF43, usage: 0x0201), Proto.Arctis7),
            "SteelSeries request goes only to the documented interface");
    }

    private static void Corsair()
    {
        byte[] Bragi(byte id, byte slot, int value, byte state = 0) => new byte[] { id, slot, 0x02, state, (byte)value, (byte)(value >> 8), 0, 0 };

        // Slipstream: заняты слоты 1 и 3; перед ответом приходит уведомление о заряде другого устройства.
        var slipstream = new FakePipe(r => r[3] switch
        {
            0x36 => One(Bragi(0, 0, 0b1010)),
            0x0F => new[] { new byte[] { 0, 2, 0x01, 0x0F, 0, 0x64, 0 }, Bragi(0, (byte)(r[1] & 7), r[1] == 0x09 ? 810 : 455) },
            _ => One(Bragi(0, (byte)(r[1] & 7), r[1] == 0x09 ? 1 : 2)),
        });
        var hi = Device(0x1B1C, 0x1BA6, "rx", usagePage: 0xFF42);
        var found = Hid.ReadCorsairDevice(slipstream, hi, Hid.CorsairDevices[0x1BA6]);
        T.Check(found.Count == 2 && found[0] is { DeviceId: "rx#slot1", Percent: 81, IsCharging: true } && found[1] is { DeviceId: "rx#slot3", Percent: 46, IsCharging: false },
            "Corsair Slipstream: every paired device has its own level");
        T.Check(slipstream.Sent.Where(r => r[3] != 0x36).All(r => r[1] is 0x09 or 0x0B) && slipstream.Sent.All(r => r.Length == 65 && r[0] == 0 && r[2] == 0x02),
            "Corsair battery requests go to the devices, not to the receiver, and only read");

        var old = new FakePipe(r => r[3] == 0x36 ? One(Bragi(0, 0, 0, state: 5)) : r[3] == 0x0F ? One(Bragi(0, 1, 500)) : Silence);
        T.Check(Hid.ReadCorsairDevice(old, hi, Hid.CorsairDevices[0x1B66]).Single() is { Percent: 50, IsCharging: null }, "Corsair receiver without the slot list: first slot only");
        var asleep = new FakePipe(r => r[3] == 0x36 ? One(Bragi(0, 0, 0b10)) : Silence);
        T.Check(Hid.ReadCorsairDevice(asleep, hi, Hid.CorsairDevices[0x1BA6]).Single() is { ReportsLevel: false, Status: WirelessBatteryStatus.NotResponding }, "Corsair mouse asleep");
        var cable = new FakePipe(r => One(Bragi(0, 0, r[3] == 0x0F ? 1000 : 1)));
        T.Check(Hid.ReadCorsairDevice(cable, hi, Hid.CorsairDevices[0x1B4C]).Single() is { Percent: 100, IsCharging: true } && cable.Sent.All(r => r[1] == 0x08), "Corsair mouse on cable answers for itself");

        // Байты из HeadsetControl tests/test_corsair_virtuoso.cpp: 810 промилле, зарядка; событие громкости 0x0E пропускается.
        var headset = new FakePipe(r => new[] { new byte[] { 0x0E, 1, 0x02, 0, 0x64, 0 }, Bragi(1, 1, r[3] == 0x0F ? 810 : 1) });
        T.Check(Hid.ReadCorsairDevice(headset, hi, Hid.CorsairDevices[0x0A64]).Single() is { Percent: 81, IsCharging: true }
            && headset.Sent.All(r => r[0] == 0x02 && r[1] == 0x09 && r[2] == 0x02), "Corsair headset uses report 2 and address 0x09");
        var noHeadset = new FakePipe(_ => One(Bragi(1, 0, 0, state: 5)));
        T.Check(!Hid.ReadCorsairDevice(noHeadset, hi, Hid.CorsairDevices[0x0A64]).Any(d => d.ReportsLevel), "Corsair receiver answering for itself is not a headset level");
        var wiredSe = new FakePipe(r => r[1] == 0x08 ? One(Bragi(1, 0, r[3] == 0x0F ? 960 : 1)) : Silence);
        T.Check(Hid.ReadCorsairDevice(wiredSe, hi, Hid.CorsairDevices[0x0A3D]).Single(d => d.ReportsLevel).Percent == 96, "Corsair Virtuoso SE on cable: second address");

        T.Check(!Hid.TryParseCorsairBragiBattery(Bragi(0, 1, 0), out _) && !Hid.TryParseCorsairBragiBattery(Bragi(0, 1, 1001), out _) && !Hid.TryParseCorsairBragiBattery(Bragi(0, 1, 500, state: 5), out _),
            "Corsair: zero, out of range and refused replies have no level");
        T.Check(Hid.SelectCorsairInterface(new[] { Device(0x1B1C, 0x0A64, "x", usagePage: 0xFFC2), Device(0x1B1C, 0x0A64, "2", usagePage: 0xFF42, usage: 2), Device(0x1B1C, 0x0A64, "1", usagePage: 0xFF42) })?.Path == "1",
            "Corsair control interface is chosen by usage");
    }

    private static void Sony()
    {
        string Parse(bool dualSense, bool bluetooth, byte state)
        {
            var r = new byte[78];
            r[dualSense ? (bluetooth ? 54 : 53) : (bluetooth ? 32 : 30)] = state;
            return Hid.TryParseSonyBatteryReport(r, dualSense, bluetooth, out int percent, out bool charging) ? percent + (charging ? "+" : "") : "none";
        }
        string Each(bool dualSense, bool bluetooth, params byte[] states) => string.Join(" ", states.Select(s => Parse(dualSense, bluetooth, s)));

        string ds = Each(true, true, 0x08, 0x13, 0x1A, 0x2A, 0xA7, 0xB3, 0xF0, 0x0B);
        T.Check(ds == "85 35+ 100+ 100 none none none none", $"DualSense level, charging, full, faults (got {ds})");
        string ds4 = Each(false, false, 0x07, 0x0A, 0x14, 0x1A, 0x1B, 0x1C, 0x1E, 0x1F, 0x0B);
        T.Check(ds4 == "75 100 45+ 100+ 100 none none none none", $"DualShock 4 level, charging, full, faults (got {ds4})");

        byte[] Report(byte id, int length, int index, byte state) { var r = new byte[length]; r[0] = id; r[index] = state; return r; }
        WirelessBatteryInfo Read(ushort pid, int input, string path, params byte[][] reports)
        {
            var pipe = new FakePipe(_ => reports);
            pipe.SetFeature(Array.Empty<byte>()); // отчёты геймпад шлёт сам, без запроса
            var info = Hid.ReadSonyDevice(pipe, Device(0x054C, pid, path, input: input));
            T.Check(pipe.Sent.Count == 1, $"nothing is sent to the gamepad {pid:X4}");
            return info;
        }

        // Упрощённый отчёт Bluetooth: 0x01 и нули до конца буфера; раньше он читался как 5 %.
        T.Check(Read(0x0CE6, 78, "p", new byte[] { 0x01, 0x80, 0x80 }) is { ReportsLevel: false, Status: WirelessBatteryStatus.NoLevel }, "DualSense simple Bluetooth report has no level");
        T.Check(Read(0x09CC, 547, "p", new byte[] { 0x01, 0x80, 0x80 }) is { ReportsLevel: false, Status: WirelessBatteryStatus.NoLevel }, "DualShock 4 simple Bluetooth report has no level");
        T.Check(Read(0x0CE6, 64, @"hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c", new byte[] { 0x01 }) is { ReportsLevel: false }, "Bluetooth is recognised by the path as well");
        T.Check(Read(0x0CE6, 78, "p", new byte[] { 0x01 }, Report(0x31, 78, 54, 0x09)) is { Percent: 95, IsCharging: false }, "DualSense full Bluetooth report after a simple one");
        T.Check(Read(0x09CC, 547, "p", Report(0x11, 78, 32, 0x05)) is { Percent: 55 }, "DualShock 4 full Bluetooth report");
        T.Check(Read(0x0CE6, 64, "p", Report(0x01, 64, 53, 0x18)) is { Percent: 85, IsCharging: true }, "DualSense USB report");
    }

    private static WirelessBatteryInfo Found(string id, string name, string transport, int percent, string? physical = null) =>
        new() { DeviceId = id, Name = name, Transport = transport, Percent = percent, PhysicalId = physical };

    private static void Merging()
    {
        string Merge(params WirelessBatteryInfo[] list) => string.Join("; ", Hid.Deduplicate(list).Select(d => $"{d.Name}={d.Percent}"));
        void Same(string actual, string expected, string name) => T.Check(actual == expected, $"{name} (got {actual})");

        var padA = Found("hid-a", "DualSense Wireless Controller", "Sony HID", 85, @"USB\VID_054C&PID_0CE6\A");
        var padB = Found("hid-b", "DualSense Wireless Controller", "Sony HID", 5, @"USB\VID_054C&PID_0CE6\B");
        Same(Merge(padA, padB), "DualSense Wireless Controller=85; DualSense Wireless Controller #2=5", "two identical gamepads are both shown");
        Same(Merge(padB, padA), "DualSense Wireless Controller #2=5; DualSense Wireless Controller=85", "numbers do not depend on the enumeration order");

        var bluetoothPad = Found("hid-c", "Wireless Controller", "Sony HID", 75, @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\7&1&0&A1B2C3D4E5F6_C00000000");
        var bluetoothNode = Found(@"BTHENUM\DEV_A1B2C3D4E5F6\7&1&0&BLUETOOTHDEVICE_A1B2C3D4E5F6", "DualSense", "Bluetooth", 70);
        Same(Merge(bluetoothPad, bluetoothNode), "Wireless Controller=75", "one gamepad by Bluetooth address");
        Same(Merge(bluetoothPad, bluetoothNode with { DeviceId = @"BTHENUM\DEV_111111111111\7&1", Name = "Wireless Controller" }), "Wireless Controller #2=75; Wireless Controller=70", "another Bluetooth address is another gamepad");

        var mouse = Found("hid-m", "MX Master 3S", "Logitech HID++", 60, @"USB\VID_046D&PID_C548\1");
        var mouseNode = Found(@"BTHLE\DEV_A1B2C3D4E5F6\7&1", "MX Master 3S", "Bluetooth", 55);
        Same(Merge(mouse, mouseNode), "MX Master 3S=60", "same name from two sources is one device");
        Same(Merge(mouse, mouse with { DeviceId = "hid-n", Percent = 20 }, mouseNode), "MX Master 3S #2=60; MX Master 3S #3=20; MX Master 3S=55", "ambiguous names are not merged");

        Same(Merge(Found("xinput:gamepad:0", "Xbox Wireless Controller", "Xbox XInput", 65), Found(@"BTHLE\DEV_0A0B0C0D0E0F\1", "Xbox Wireless Controller", "Bluetooth", 48)),
            "Xbox Wireless Controller=48", "exact Bluetooth level wins over XInput steps");
        Same(Merge(Found(@"BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}_LOCALMFG&0000\7&1&0&A1B2C3D4E5F6_C00000000", "Buds Hands-Free", "Bluetooth", 40), Found(@"BTHENUM\DEV_A1B2C3D4E5F6\7&1", "Buds", "Bluetooth", 40)),
            "Buds=40", "profiles of one Bluetooth headset are one device");
        T.Check(Hid.BluetoothAddress(@"BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_LOCALMFG&0000\7&1&0&000000000000_00000000") == null
            && Hid.BluetoothAddress(@"USB\VID_054C&PID_0CE6\A1B2C3D4E5F6") == null, "no Bluetooth address in local and USB nodes");
    }

    private static void HangingDevice()
    {
        using var driver = new ManualResetEventSlim();
        using var late = new ManualResetEventSlim();
        int stuckReads = 0, goodLevel = 80;
        var stages = new[]
        {
            new Hid.PollStage("stuck", "Fake HID", _ =>
            {
                Interlocked.Increment(ref stuckReads);
                driver.Wait();
                late.Set();
                return new List<WirelessBatteryInfo> { Found("stuck", "Stuck", "Fake HID", 1) };
            }),
            new Hid.PollStage("broken", "Fake HID", _ => throw new InvalidOperationException("boom")),
            new Hid.PollStage("good", "Fake HID", _ => new List<WirelessBatteryInfo> { Found("good", "Good", "Fake HID", goodLevel) }),
        };
        using var service = new WirelessBatteryService(() => stages, null, TimeSpan.FromSeconds(1));
        try
        {
            var first = service.RefreshAsync().GetAwaiter().GetResult();
            T.Check(first.Single() is { Name: "Good", Percent: 80 }, "a hanging driver and a failing device do not stop the others");
            T.Check(service.GetDiagnostics().Any(d => d is { DeviceId: "stuck", Status: WirelessBatteryStatus.NotResponding })
                && service.GetDiagnostics().Any(d => d is { DeviceId: "broken", Status: WirelessBatteryStatus.Error }), "both are visible in diagnostics");

            goodLevel = 79;
            var second = service.RefreshAsync().GetAwaiter().GetResult();
            T.Check(second.Single().Percent == 79 && stuckReads == 1, "the hanging device is not opened a second time");

            driver.Set();
            T.Check(late.Wait(5000) && service.GetDevices().Single().Name == "Good", "a late result is not published");
            bool returned = SpinWait.SpinUntil(() => service.RefreshAsync().GetAwaiter().GetResult().Any(d => d.Name == "Stuck"), 5000);
            T.Check(returned, "the device returns after its driver answers");
        }
        finally { driver.Set(); }
    }

    private static void StaleValues()
    {
        DateTime now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim(true);
        var stage = new Hid.PollStage("mouse", "Fake HID", _ =>
        {
            started.Set();
            release.Wait();
            return new List<WirelessBatteryInfo> { Found("mouse", "Mouse", "Fake HID", 50) };
        });
        using var service = new WirelessBatteryService(() => new[] { stage }, () => now, TimeSpan.FromSeconds(30));
        IReadOnlyList<WirelessBatteryInfo>? published = null;
        service.Updated += d => published = d;

        service.RefreshAsync().GetAwaiter().GetResult();
        T.Check(published?.Count == 1 && WirelessBatteryService.LatestRefreshUtc == now && service.LastRefreshUtc == now, "refresh time is the time of the poll");

        started.Reset();
        release.Reset();
        var running = service.RefreshAsync();
        try
        {
            T.Check(started.Wait(5000), "second poll is running");
            now = now.AddSeconds(30);
            var during = service.RefreshAsync();
            T.Check(during.IsCompleted && during.Result.Count == 1, "a refresh during a running one returns at once with the current values");
            now = now.AddMinutes(3);
            T.Check(service.RefreshAsync().GetAwaiter().GetResult().Count == 0 && published?.Count == 0 && WirelessBatteryService.LatestDevices.Count == 0, "values older than two minutes are dropped");
        }
        finally { release.Set(); }
        T.Check(running.GetAwaiter().GetResult().Count == 1 && WirelessBatteryService.LatestDevices.Count == 1, "the finished poll brings the values back");
        service.Clear();
        T.Check(published?.Count == 0 && service.GetDevices().Count == 0 && WirelessBatteryService.LatestDevices.Count == 0, "Clear removes the shown values");
    }

    /// <summary>Чтение и запись с тайм-аутом на собственном канале: та же асинхронная работа с файлом, что и у HID.</summary>
    private static void OverlappedTimeouts()
    {
        string name = "PulseEye.Tests." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 64, 64);
        T.Check(Hid.HidNative.OpenOverlapped(@"\\.\pipe\" + name, out IntPtr handle), "test pipe opened");
        try
        {
            server.WaitForConnection();
            var buffer = new byte[4];
            T.Check(!Hid.HidNative.ReadWithTimeout(handle, buffer, 20, out int got) && got == 0, "read without data times out");
            server.Write(new byte[] { 1, 2, 3, 4 });
            // Отменённое чтение не должно ни забрать эти байты, ни позже записать их в старый буфер.
            var next = new byte[4];
            T.Check(Hid.HidNative.ReadWithTimeout(handle, next, 2000, out got) && got == 4 && next.SequenceEqual(new byte[] { 1, 2, 3, 4 }) && buffer.All(b => b == 0),
                "the cancelled read leaves the next report intact");
            T.Check(Hid.HidNative.WriteWithTimeout(handle, new byte[] { 5, 6 }, 2000) && server.ReadByte() == 5 && server.ReadByte() == 6, "write completes");
        }
        finally { Hid.HidNative.Close(handle); }
        T.Check(!Hid.HidNative.ReadWithTimeout(new IntPtr(-1), new byte[4], 20, out _) && !Hid.HidNative.WriteWithTimeout(new IntPtr(-1), new byte[4], 20), "invalid handle fails at once");
    }
}
