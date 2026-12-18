using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace MicroManager;

// 輪郭は PNG の座標、引き出し線は中央の 700 × 440 の座標。
internal record PadButton(string Id, string Label, string Default, int Offset, int Mask, string Wire, string Outline);

internal static class Micro
{
    public const int L2Mask = 1 << 14, R2Mask = 1 << 15;
    const string DPadCenter = "M335.5 410.5";

    // Offset は保存データ上の位置、Mask は物理ボタンの入力通知に対応する。
    public static readonly PadButton[] Buttons =
    [
        new("L2", "L2", "L", 0x24, L2Mask, "H206L246 69", "M389 76V57Q391 43 402 43H485Q492 43 492 51V76Z"),
        new("L", "L", "K", 0x1C, 1 << 10, "H128L161 76", "M49 198C80 107 174 43 269 43H366Q379 43 388 58V76H264C175 76 104 117 61 204Q49 205 49 198Z"),
        new("Minus", "−", "N", 0x34, 1 << 3, "H242L278 155", Circle(544, 256, 42)),
        new("Up", "↑", "C", 0x44, 1 << 9, "H135L183 177", DPadCenter + "L279 354V258Q279 235 302 235H369Q392 235 392 258V354Z"),
        new("Left", "←", "E", 0x4C, 1 << 7, "H104L133 227", DPadCenter + "L279 467H183Q160 467 160 444V377Q160 354 183 354H279Z"),
        new("Right", "→", "F", 0x50, 1 << 6, "H118L193 224H231", DPadCenter + "L392 354H488Q511 354 511 377V444Q511 467 488 467H392Z"),
        new("Down", "↓", "D", 0x48, 1 << 8, "H116L184 281", DPadCenter + "L392 467V563Q392 586 369 586H302Q279 586 279 563V467Z"),
        new("Star", "★", "", 0x3C, 1 << 16, "H154L277 286H292", Circle(592, 557, 55)),
        new("R2", "R2", "R", 0x28, R2Mask, "H494L454 69", "M853 76V50Q853 43 860 43H943Q952 43 958 57V76Z"),
        new("R", "R", "M", 0x20, 1 << 11, "H572L539 76", "M1294 198C1263 107 1169 43 1074 43H977Q964 43 958 58V76H1079C1168 76 1239 117 1282 204Q1294 205 1294 198Z"),
        new("Plus", "＋", "O", 0x38, 1 << 0, "H458L422 155", Circle(800, 256, 42)),
        new("X", "X", "H", 0x14, 1 << 4, "H564L519 174", Circle(1008, 278, 66)),
        new("A", "A", "G", 0x0C, 1 << 13, "H606L576 228", Circle(1141, 410, 66)),
        new("Y", "Y", "I", 0x18, 1 << 5, "H606L499 224H464", Circle(875, 410, 66)),
        new("B", "B", "J", 0x10, 1 << 12, "H579L513 300", Circle(1008, 543, 66)),
        new("Heart", "❤", "S", 0x40, 1 << 17, "H546L423 286H408", Circle(752, 557, 55))
    ];

    static string Circle(int x, int y, int r) =>
        $"M{x-r} {y}A{r} {r} 0 1 0 {x+r} {y}A{r} {r} 0 1 0 {x-r} {y}Z";

    public static Dictionary<string, string[]> Defaults() => Buttons.ToDictionary(
        b => b.Id, b => b.Default == "" ? Array.Empty<string>() : ["Key" + b.Default]);
}

internal static class KeyboardMap
{
    static readonly Dictionary<Key, string> Input = new();
    static readonly Dictionary<int, string> ScanCodes = new();
    static readonly Dictionary<string, (string Label, byte Usage)> Codes = new();

    static KeyboardMap()
    {
        void Add(Key key, string code, int usage, string? label = null, int scan = 0)
        {
            if (key != Key.None) Input.Add(key, code);
            if (scan != 0) ScanCodes.Add(scan, code);
            Codes.Add(code, (label ?? code, checked((byte)usage)));
        }
        for (int i = 0; i < 26; i++)
        {
            string letter = ((char)('A' + i)).ToString();
            Add(Key.A + i, "Key" + letter, 4 + i, letter);
        }
        for (int i = 0; i < 10; i++)
        {
            Add(Key.D0 + i, "Digit" + i, i == 0 ? 0x27 : 0x1D + i, i.ToString());
            Add(Key.NumPad0 + i, "Numpad" + i, i == 0 ? 0x62 : 0x58 + i, "Num " + i);
        }
        for (int i = 0; i < 24; i++)
            Add(Key.F1 + i, "F" + (i + 1), i < 12 ? 0x3A + i : 0x68 + i - 12);

        Add(Key.Enter, "Enter", 0x28);
        Add(Key.Escape, "Escape", 0x29, "Esc");
        Add(Key.Back, "Backspace", 0x2A);
        Add(Key.Tab, "Tab", 0x2B);
        Add(Key.Space, "Space", 0x2C);
        Add(Key.OemMinus, "Minus", 0x2D, "−", scan: 0x0C);
        Add(Key.OemPlus, "Equal", 0x2E, "=", scan: 0x0D);
        Add(Key.OemOpenBrackets, "BracketLeft", 0x2F, "[", scan: 0x1A);
        Add(Key.OemCloseBrackets, "BracketRight", 0x30, "]", scan: 0x1B);
        Add(Key.OemPipe, "Backslash", 0x31, "\\", scan: 0x2B);
        Add(Key.OemSemicolon, "Semicolon", 0x33, ";", scan: 0x27);
        Add(Key.OemQuotes, "Quote", 0x34, "'", scan: 0x28);
        Add(Key.OemTilde, "Backquote", 0x35, "\u0060", scan: 0x29);
        Add(Key.OemComma, "Comma", 0x36, ",", scan: 0x33);
        Add(Key.OemPeriod, "Period", 0x37, ".", scan: 0x34);
        Add(Key.OemQuestion, "Slash", 0x38, "/", scan: 0x35);
        Add(Key.CapsLock, "CapsLock", 0x39, "Caps");
        Add(Key.PrintScreen, "PrintScreen", 0x46, "PrtSc");
        Add(Key.Scroll, "ScrollLock", 0x47, "Scroll");
        Add(Key.Pause, "Pause", 0x48);
        Add(Key.Insert, "Insert", 0x49, "Ins");
        Add(Key.Home, "Home", 0x4A);
        Add(Key.PageUp, "PageUp", 0x4B, "PgUp");
        Add(Key.Delete, "Delete", 0x4C, "Del");
        Add(Key.End, "End", 0x4D);
        Add(Key.PageDown, "PageDown", 0x4E, "PgDn");
        Add(Key.Right, "ArrowRight", 0x4F, "→");
        Add(Key.Left, "ArrowLeft", 0x50, "←");
        Add(Key.Down, "ArrowDown", 0x51, "↓");
        Add(Key.Up, "ArrowUp", 0x52, "↑");
        Add(Key.NumLock, "NumLock", 0x53);
        Add(Key.Divide, "NumpadDivide", 0x54, "Num /");
        Add(Key.Multiply, "NumpadMultiply", 0x55, "Num ×");
        Add(Key.Subtract, "NumpadSubtract", 0x56, "Num −");
        Add(Key.Add, "NumpadAdd", 0x57, "Num +");
        Add(Key.None, "NumpadEnter", 0x58, "Num Enter", scan: 0x11C);
        Add(Key.Decimal, "NumpadDecimal", 0x63, "Num .");
        Add(Key.Oem102, "IntlRo", 0x87, "ろ", scan: 0x73);
        Add(Key.None, "IntlYen", 0x89, "¥", scan: 0x7D);
        Add(Key.LeftCtrl, "ControlLeft", 0xE0, "Ctrl");
        Add(Key.LeftShift, "ShiftLeft", 0xE1, "Shift");
        Add(Key.LeftAlt, "AltLeft", 0xE2, "Alt");
        Add(Key.LWin, "MetaLeft", 0xE3, "Win");
        Add(Key.RightCtrl, "ControlRight", 0xE4, "右Ctrl");
        Add(Key.RightShift, "ShiftRight", 0xE5, "右Shift");
        Add(Key.RightAlt, "AltRight", 0xE6, "右Alt");
        Add(Key.RWin, "MetaRight", 0xE7, "右Win");
    }

    // 記号は文字に変換すると日本語配列で位置が変わるためスキャンコードを優先する。
    public static string? Code(Key key, int scan = 0) =>
        ScanCodes.GetValueOrDefault(scan) ?? Input.GetValueOrDefault(key);

    public static bool Supports(string code) => Codes.ContainsKey(code);
    public static byte Usage(string code) => Codes[code].Usage;
    public static string Label(string code) => Codes[code].Label;
    public static string Display(string[] keys) => keys.Length == 0 ? "未割当" : string.Join(" + ", keys.Select(Label));
}

internal sealed class Chord
{
    readonly HashSet<Key> held = [];
    readonly List<string> keys = [];
    public string? Error { get; private set; }
    public string[] Keys => keys.ToArray();
    public bool Holding => held.Count != 0;

    // 画面上の Win は押下中の実キーに数えず、次の同時押しに含める。
    public void ToggleWindowsKey(Key key)
    {
        if (Holding || key is not (Key.LWin or Key.RWin)) return;
        string code = KeyboardMap.Code(key)!;
        if (!keys.Remove(code)) keys.Add(code);
    }

    public void Clear()
    {
        held.Clear();
        keys.Clear();
        Error = null;
    }

    public void Press(Key key, string? code)
    {
        if (!held.Add(key)) return;
        if (code == null) Error = "このキーは割り当てられません";
        else if (!keys.Contains(code))
        {
            if (keys.Count == 4) Error = "同時押しは4キーまでです";
            else keys.Add(code);
        }
    }

    public string[]? Release(Key key)
    {
        if (!held.Remove(key) || held.Count != 0) return null;
        var result = Error == null ? Keys : null;
        Clear();
        return result;
    }
}
