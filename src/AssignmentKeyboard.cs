using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace MicroManager;

public partial class MainWindow
{
    const int WH_KEYBOARD_LL = 13, LLKHF_EXTENDED = 1, LLKHF_UP = 0x80;
    delegate nint KeyboardProc(int code, nint message, nint data);

    [DllImport("user32.dll")]
    static extern nint SetWindowsHookExW(int id, KeyboardProc procedure, nint module, uint thread);
    [DllImport("user32.dll")]
    static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll")]
    static extern nint GetModuleHandleW(nint name);

    nint keyboardHook, captureWindow;
    KeyboardProc? keyboardProc;
    readonly HashSet<int> intercepted = [];

    bool StartAssignmentKeyboard()
    {
        captureWindow = new WindowInteropHelper(this).Handle;
        if (!IsActive || captureWindow == 0 || GetForegroundWindow() != captureWindow) return false;
        keyboardProc = FilterAssignmentKey;
        keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, keyboardProc, GetModuleHandleW(0), 0);
        return keyboardHook != 0;
    }

    void StopAssignmentKeyboard()
    {
        var hook = keyboardHook;
        keyboardHook = 0;
        if (hook != 0) UnhookWindowsHookEx(hook);
        keyboardProc = null;
        intercepted.Clear();
    }

    // Win は WPF のプレビューより先に Windows が処理する。受付中かつ前面のときだけ対象にする。
    nint FilterAssignmentKey(int code, nint message, nint data)
    {
        if (code == 0 && keyboardHook != 0 && pane == CapturePane && IsActive &&
            GetForegroundWindow() == captureWindow)
        {
            // KBDLLHOOKSTRUCT の先頭 3 フィールド。受付開始前から押されていたキーの解放は通す。
            int vk = Marshal.ReadInt32(data);
            int scan = Marshal.ReadInt32(data, 4);
            int flags = Marshal.ReadInt32(data, 8);
            if (QueueAssignmentKey(vk, scan, flags)) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    internal bool QueueAssignmentKey(int vk, int scan, int flags)
    {
        if (pane != CapturePane) return false;
        bool down = (flags & LLKHF_UP) == 0;
        if (down && !intercepted.Add(vk)) return true;
        if (!down && !intercepted.Remove(vk)) return false;
        if ((flags & LLKHF_EXTENDED) != 0) scan |= 0x100;

        // 描画と確定はフックから戻ってから行う。取り消し後に届いた入力は次の割り当てに渡さない。
        var capture = paneClosed;
        Dispatcher.InvokeAsync(() =>
        {
            if (capture == paneClosed && pane == CapturePane)
                CaptureKey(KeyInterop.KeyFromVirtualKey(vk), scan, down);
        });
        return true;
    }
}
