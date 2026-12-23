using System.Globalization;

namespace SysPulse.Services;

/// <summary>Разбор и форматирование пользовательских сочетаний клавиш (например, Ctrl+Alt+S).</summary>
public static class HotkeyBinding
{
    public sealed record Parsed(string Text, uint Modifiers, uint VirtualKey);

    public static bool TryParse(string? text, out Parsed result)
    {
        result = new Parsed("", 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        uint mods = 0, vk = 0;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        foreach (var raw in parts)
        {
            string p = raw.ToLowerInvariant();
            switch (p)
            {
                case "ctrl": case "control": case "ctl": mods |= Native.MOD_CONTROL; break;
                case "alt": case "menu": mods |= Native.MOD_ALT; break;
                case "shift": mods |= 0x0004; break;
                case "win": case "windows": case "super": mods |= 0x0008; break;
                default:
                    if (vk != 0) return false;
                    vk = ParseKey(p);
                    break;
            }
        }
        if (mods == 0 || vk == 0) return false;
        result = new Parsed(Format(mods, vk), mods, vk);
        return true;
    }

    private static uint ParseKey(string p)
    {
        if (p.Length == 1)
        {
            char c = char.ToUpperInvariant(p[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
            if (p == "`") return 0xC0; if (p == "-") return 0xBD; if (p == "=") return 0xBB;
            if (p == "[") return 0xDB; if (p == "]") return 0xDD; if (p == "\\") return 0xDC;
            if (p == ";") return 0xBA; if (p == "'") return 0xDE; if (p == ",") return 0xBC;
            if (p == ".") return 0xBE; if (p == "/") return 0xBF;
            return 0;
        }
        if (p.Length is 2 or 3 && p[0] == 'f' && int.TryParse(p[1..], out int n) && n is >= 1 and <= 24) return (uint)(0x70 + n - 1);
        return p switch
        {
            "space" => 0x20, "tab" => 0x09, "enter" or "return" => 0x0D, "insert" => 0x2D, "delete" or "del" => 0x2E,
            "home" => 0x24, "end" => 0x23, "pageup" or "pgup" => 0x21, "pagedown" or "pgdn" => 0x22,
            "pause" => 0x13, "printscreen" or "prtsc" => 0x2C, "backspace" or "back" => 0x08,
            "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27,
            _ => 0,
        };
    }

    public static string Format(uint mods, uint vk)
    {
        var parts = new List<string>();
        if ((mods & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & Native.MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & 0x0004) != 0) parts.Add("Shift");
        if ((mods & 0x0008) != 0) parts.Add("Win");
        string key;
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9') key = ((char)vk).ToString();
        else if (vk is >= 0x70 and <= 0x87) key = "F" + (vk - 0x70 + 1).ToString(CultureInfo.InvariantCulture);
        else key = vk switch
        {
            0x20 => "Space", 0x09 => "Tab", 0x0D => "Enter", 0x2D => "Insert", 0x2E => "Delete", 0x24 => "Home", 0x23 => "End",
            0x21 => "PageUp", 0x22 => "PageDown", 0x13 => "Pause", 0x2C => "PrintScreen", 0x08 => "Backspace",
            0x26 => "Up", 0x28 => "Down", 0x25 => "Left", 0x27 => "Right",
            0xC0 => "`", 0xBD => "-", 0xBB => "=", 0xDB => "[", 0xDD => "]", 0xDC => "\\",
            0xBA => ";", 0xDE => "'", 0xBC => ",", 0xBE => ".", 0xBF => "/",
            _ => "?",
        };
        parts.Add(key);
        return string.Join("+", parts);
    }
}
