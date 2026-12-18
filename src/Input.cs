using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace MicroManager;

public partial class MainWindow
{
    readonly Chord chord = new();
    readonly DispatcherTimer holdTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    readonly Stopwatch held = new();
    PadButton target = null!;
    bool? pressedOnUndo;
    Key? holdKey;

    internal void BeginCapture(PadButton b)
    {
        if (pane != null) return;
        target = b;
        TargetName.Text = b.Label;
        CurrentKeys.Text = KeyboardMap.Display(Current.Draft.Bindings[b.Id]);
        UndoLabel.Text = KeyboardMap.Display(Current.Original.Bindings[b.Id]) + " に戻す";
        UndoButton.Visibility = Current.Changed(b.Id) ? Visibility.Visible : Visibility.Collapsed;
        LeftHint.Text = "キャンセル";
        chord.Clear();
        ShowPane(CapturePane);
        WinOptions.Visibility = StartAssignmentKeyboard() ? Visibility.Collapsed : Visibility.Visible;
        ShowKeys();
    }

    void Assign(string[] keys)
    {
        Current.Draft.Bindings[target.Id] = keys;
        ClosePane();
        RefreshDraft();
    }

    Border Keycap(string label)
    {
        var cap = new Border
        {
            BorderThickness = new Thickness(1, 1, 1, 3), CornerRadius = new CornerRadius(7),
            Margin = new Thickness(3, 0, 3, 0), Padding = new Thickness(10, 5, 10, 5),
            Child = new TextBlock { Text = label, FontSize = 15, FontWeight = FontWeights.SemiBold }
        };
        cap.SetResourceReference(Border.BackgroundProperty, "Surface");
        cap.SetResourceReference(Border.BorderBrushProperty, "Edge");
        return cap;
    }

    void ShowKeys(string? error = null)
    {
        Keycaps.Children.Clear();
        string[] keys = chord.Keys;
        WinLeft.SetResourceReference(StyleProperty, keys.Contains("MetaLeft") ? "Primary" : typeof(Button));
        WinRight.SetResourceReference(StyleProperty, keys.Contains("MetaRight") ? "Primary" : typeof(Button));
        ConfirmWin.IsEnabled = keys.Length > 0 && !chord.Holding;
        if (keys.Length == 0) Keycaps.Children.Add(Keycap("…"));
        foreach (string code in keys) Keycaps.Children.Add(Keycap(KeyboardMap.Label(code)));

        error ??= chord.Error;
        InputHint.SetResourceReference(TextBlock.ForegroundProperty, error == null ? "Muted" : "Warning");
        if (error != null) InputHint.Text = error;
        else if (keys.Length == 0)
            InputHint.Text = keyboardHook != 0 ? "Windows キーも直接入力できます" : "Windows キーは下のボタンから選択してください";
        else if (ConfirmWin.IsEnabled) InputHint.Text = "組み合わせるキーを押すか、Win だけなら「確定」";
        else if (keys.Any(k => KeyboardMap.Usage(k) is >= 0x2D and <= 0x38 or 0x87 or 0x89))
            InputHint.Text = "記号の入力はキーボード配列によって変わります";
        else InputHint.Text = "すべてのキーを離すと確定します";
    }

    void ToggleWin(object sender, RoutedEventArgs e)
    {
        if (held.IsRunning || chord.Holding) return;
        chord.ToggleWindowsKey(sender == WinLeft ? Key.LWin : Key.RWin);
        ShowKeys();
    }

    void ConfirmWindowsKey(object sender, RoutedEventArgs e)
    {
        if (ConfirmWin.IsEnabled && !held.IsRunning) Assign(chord.Keys);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int scan = scanCode;
        scanCode = 0;
        if (pane == CapturePane)
        {
            e.Handled = true;
            if (!e.IsRepeat) CaptureKey(key, scan, true);
            return;
        }
        if (key == Key.Escape)
        {
            if (pane != null) ClosePane();
            else if (Menus.IsVisible) HideMenus();
            else if (!changingInput) StopKeyboardSearch();
            e.Handled = true;
        }
        if (key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && pane == null && !syncing && Current.Dirty)
        {
            e.Handled = true;
            if (!e.IsRepeat) SaveClick(this, e);
        }
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (pane != CapturePane) return;
        e.Handled = true;
        CaptureKey(e.Key == Key.System ? e.SystemKey : e.Key, 0, false);
    }

    void CaptureKey(Key key, int scan, bool down)
    {
        if (held.IsRunning) return;
        if (down)
        {
            chord.Press(key, key is Key.ImeProcessed or Key.DeadCharProcessed ? null : KeyboardMap.Code(key, scan));
            ShowKeys();
            return;
        }
        string? error = chord.Error;
        var result = chord.Release(key);
        if (result != null) Assign(result);
        else if (!chord.Holding && error != null) ShowKeys(error);
    }

    void UndoHover(object sender, MouseEventArgs e)
    {
        LeftHint.Text = UndoButton.IsMouseOver ? "元に戻す" : "キャンセル";
        LeftHint.SetResourceReference(TextBlock.ForegroundProperty, UndoButton.IsMouseOver ? "Emphasis" : "Muted");
    }

    bool OnUndo(Point mouse) => UndoButton.IsVisible && new Rect(UndoButton.RenderSize).Contains(mouse);

    bool WinClick(MouseButtonEventArgs e) => e.ChangedButton == MouseButton.Left && !held.IsRunning &&
        (WinOptions.IsMouseCaptureWithin || WinOptions.IsMouseOver ||
         e.OriginalSource is System.Windows.Media.Visual hit && WinOptions.IsAncestorOf(hit));

    void CaptureMouseButton(object sender, MouseButtonEventArgs e)
    {
        if (pane != CapturePane) return;
        if (WinClick(e)) { pressedOnUndo = null; return; }
        e.Handled = true;
        bool down = e.RoutedEvent == Mouse.PreviewMouseDownEvent;
        if (e.ChangedButton == MouseButton.Left)
            CaptureLeft(down, OnUndo(e.GetPosition(UndoButton)));
        else if (e.ChangedButton == MouseButton.Right)
        {
            if (!down) StopHold();
            else if (pressedOnUndo == null && !WinOptions.IsMouseCaptureWithin) StartHold();
        }
    }

    // 押下と解放が同じ領域で完結したときだけ操作を確定する。
    internal void CaptureLeft(bool down, bool overUndo)
    {
        if (pane != CapturePane || held.IsRunning) return;
        if (down) { pressedOnUndo = overUndo; return; }
        bool sameTarget = pressedOnUndo == overUndo;
        pressedOnUndo = null;
        if (!sameTarget) return;
        if (overUndo)
        {
            Current.Undo(target.Id);
            RefreshDraft();
        }
        ClosePane();
    }

    void HoldDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!held.IsRunning && RemoveButton.CaptureMouse()) StartHold();
    }

    void HoldUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        StopHold();
    }

    void HoldLeave(object sender, MouseEventArgs e)
    {
        if (holdKey == null) StopHold();
    }

    void HoldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        e.Handled = true;
        if (!e.IsRepeat && !held.IsRunning) StartHold(e.Key);
    }

    void HoldKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == holdKey) { e.Handled = true; StopHold(); }
    }

    void StartHold(Key? key = null)
    {
        chord.Clear();
        if (pane == CapturePane) ShowKeys();
        holdKey = key;
        held.Restart();
        holdTimer.Start();
    }

    void TickHold(object? sender, EventArgs e)
    {
        bool capture = pane == CapturePane;
        bool pressed = holdKey != null ? RemoveButton.IsKeyboardFocused && Keyboard.IsKeyDown(holdKey.Value) :
            capture ? Mouse.RightButton == MouseButtonState.Pressed && Shade.IsMouseOver :
            Mouse.LeftButton == MouseButtonState.Pressed && RemoveButton.IsMouseOver;
        UpdateHold(pressed && IsActive, held.Elapsed);
    }

    internal void UpdateHold(bool pressed, TimeSpan elapsed)
    {
        if (!held.IsRunning) return;
        if (!pressed) { StopHold(); return; }
        double progress = Math.Min(1, elapsed.TotalSeconds);
        if (pane == CapturePane) CaptureProgress.Width = progress * CapturePane.ActualWidth;
        else RemoveProgress.Width = progress * RemoveButton.ActualWidth;
        if (progress >= 1) Assign([]);
    }

    void StopHold()
    {
        holdTimer.Stop();
        held.Reset();
        holdKey = null;
        CaptureProgress.Width = RemoveProgress.Width = 0;
        if (RemoveButton.IsMouseCaptured) RemoveButton.ReleaseMouseCapture();
    }
}
