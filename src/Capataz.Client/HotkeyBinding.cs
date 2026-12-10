namespace Capataz.Client;

/// <summary>
/// A global hotkey in Win32 terms (RegisterHotKey): <see cref="Modifiers"/> are MOD_* flags and <see cref="VirtualKey"/>
/// a VK_* code. Parsed from text such as "Ctrl+Alt+K", "Ctrl+Shift+Space" or "Win+F12".
/// </summary>
public sealed record HotkeyBinding(uint Modifiers, uint VirtualKey, string Display)
{
    public const string Default = "Ctrl+Alt+K";

    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    /// <summary>
    /// Parses <paramref name="text"/>. "off", "none" or empty-after-trim disable the hotkey (true with a null binding).
    /// A binding needs at least one modifier, except for function keys.
    /// </summary>
    public static bool TryParse(string? text, out HotkeyBinding? binding, out string? error)
    {
        binding = null;
        error = null;
        var raw = (text ?? "").Trim();
        if (raw.Length == 0 || raw.Equals("off", StringComparison.OrdinalIgnoreCase) || raw.Equals("none", StringComparison.OrdinalIgnoreCase))
            return true;

        uint mods = 0;
        uint? key = null;
        string? keyName = null;
        var parts = raw.Split('+', StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                error = $"Invalid hotkey '{raw}'.";
                return false;
            }
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= ModControl; continue;
                case "alt": mods |= ModAlt; continue;
                case "shift": mods |= ModShift; continue;
                case "win" or "windows" or "super": mods |= ModWin; continue;
            }
            if (key is not null)
            {
                error = $"Hotkey '{raw}' names more than one key.";
                return false;
            }
            if (KeyCode(part) is not { } vk)
            {
                error = $"Unknown key '{part}' in hotkey '{raw}'.";
                return false;
            }
            key = vk;
            keyName = part.Length == 1 ? part.ToUpperInvariant() : char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant();
        }

        if (key is null)
        {
            error = $"Hotkey '{raw}' has no key.";
            return false;
        }
        var isFunctionKey = key >= 0x70 && key <= 0x87;
        if (mods == 0 && !isFunctionKey)
        {
            error = $"Hotkey '{raw}' needs a modifier (Ctrl, Alt, Shift or Win).";
            return false;
        }

        var names = new List<string>();
        if ((mods & ModControl) != 0) names.Add("Ctrl");
        if ((mods & ModAlt) != 0) names.Add("Alt");
        if ((mods & ModShift) != 0) names.Add("Shift");
        if ((mods & ModWin) != 0) names.Add("Win");
        names.Add(keyName!);
        binding = new HotkeyBinding(mods, key.Value, string.Join('+', names));
        return true;
    }

    private static uint? KeyCode(string name)
    {
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
            return null;
        }
        var lower = name.ToLowerInvariant();
        if (lower[0] == 'f' && int.TryParse(lower[1..], out var f) && f is >= 1 and <= 24)
            return (uint)(0x70 + f - 1);
        return lower switch
        {
            "space" => 0x20,
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "esc" or "escape" => 0x1B,
            "home" => 0x24,
            "end" => 0x23,
            "insert" or "ins" => 0x2D,
            "pause" => 0x13,
            _ => null,
        };
    }
}
