using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MicroManager.Tests;

static partial class Program
{
    static void WindowTests(string root)
    {
        var app = new App();
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var store = new ProfileStore(root);
        store.Save(Slot.Create(Profile.New("標準")));
        store.Save(Slot.Create(Profile.New("画像編集")));
        store.SaveSettings(new Preferences { Theme = "dark" });
        var w = OpenWindow(store);
        Check(w.Photo.Source is BitmapSource { PixelWidth: 1345, PixelHeight: 804 } &&
            w.Photo.Opacity == .5 && !w.Lamp.IsVisible && !w.SyncButton.IsEnabled, "offline WPF image");
        Check(!w.SaveButton.IsEnabled && w.ExportButton.IsEnabled && w.Wires.Children.Count == 16, "saved UI");
        HitTargets(w);
        KeyAssignments(w, store);
        ProfileActions(w, store);
        Theme(w, store);
        w.Close();

        ImportProfiles(Path.Combine(root, "import"));
        StartupProfiles(Path.Combine(root, "startup"));
        AutoConnect(store);
        PairingGuide(store);
        app.Shutdown();
    }

    static MainWindow OpenWindow(ProfileStore store, TestBluetooth? radio = null, bool autoStart = false)
    {
        var window = new MainWindow(store, radio ?? new TestBluetooth(), autoStart)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -16000,
            ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        Pump();
        return window;
    }

    static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(45) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    static void Until(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? condition = null)
    {
        long start = Environment.TickCount64;
        while (!done())
        {
            if (Environment.TickCount64 - start > 3000) throw new TimeoutException(condition);
            Pump();
        }
    }

    static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    static void StartupProfiles(string root)
    {
        var store = new ProfileStore(root);
        var standard = Slot.Create(Profile.New("標準"));
        standard.Draft.Bindings["X"] = ["KeyP"];
        store.Save(standard);
        var other = Slot.Create(Profile.New("画像編集"));
        store.Save(other);
        var copy = Path.Combine(store.Folder, "copy.json");
        File.Copy(Path.Combine(store.Folder, standard.FileName), copy);
        store.SaveSettings(new Preferences { Order = [standard.FileName, other.FileName], Selected = other.FileName });

        var w = OpenWindow(store);
        Check(!w.QuestionPane.IsVisible && !w.Current.Dirty && w.Current.FileName == other.FileName,
            "duplicate standard does not interrupt startup or replace the selected profile");
        Click(w.ProfilesButton);
        Check(w.ProfileList.Children.Count == 2 && Directory.GetFiles(store.Folder, "*.json").Length == 3,
            "show identical standards once without adding or removing files");
        w.Close();

        store.SaveSettings(new Preferences { Order = [standard.FileName, other.FileName], Selected = "copy.json" });
        w = OpenWindow(store);
        Check(!w.QuestionPane.IsVisible && !w.Current.Dirty && w.Current.FileName == "copy.json" &&
            w.Current.Draft.SameAs(standard.Original), "reuse the selected saved standard and its bindings");
        w.Current.Draft.Bindings["X"] = ["KeyZ"];
        store.Save(w.Current);
        w.Close();
        w = OpenWindow(store);
        Check(!w.QuestionPane.IsVisible && w.Current.FileName == "copy.json" &&
            w.Current.Draft.Bindings["X"].SequenceEqual(["KeyZ"]) &&
            ProfileStore.Read(Path.Combine(store.Folder, standard.FileName)).SameAs(standard.Original),
            "reopen the edited standard without overwriting the other copy");
        Check(w.ProfileName.Text == "標準 (2)" && ProfileStore.Read(copy).Name == "標準",
            "distinguish different standard bindings without renaming files");
        w.Close();

        File.Delete(copy);
        store.SaveSettings(new Preferences { Selected = "missing.json", Order = [other.FileName] });
        w = OpenWindow(store);
        Check(w.Current.FileName == standard.FileName && !w.Current.Dirty && !w.QuestionPane.IsVisible,
            "a missing selection falls back to the existing standard");
        w.Close();

        File.WriteAllText(Path.Combine(store.Folder, "broken.json"), "{");
        w = OpenWindow(store);
        Check(w.QuestionPane.IsVisible && w.Detail.Text.Contains("broken.json") &&
            w.Current.FileName == standard.FileName && !w.Current.Dirty,
            "report a broken file without creating a standard or discarding the existing one");
        Click(w.ConfirmChoice);
        w.Close();
    }

    static void ImportProfiles(string root)
    {
        var store = new ProfileStore(root);
        var original = Slot.Create(Profile.New("画像編集"));
        store.Save(original);
        string source = Path.Combine(root, "shared.json");
        var data = Profile.New("画像編集");
        data.Bindings["A"] = ["ControlLeft", "KeyZ"];
        ProfileStore.SaveProfile(source, data, false);
        var bytes = File.ReadAllBytes(source);

        var w = OpenWindow(store);
        var first = w.Current;
        first.Draft.Bindings["X"] = ["KeyP"];
        var canceled = w.ImportAsync(source);
        Click(w.CancelChoice);
        Check(canceled.IsCompletedSuccessfully && first == w.Current && first.Dirty && store.Load([]).Count == 1,
            "cancel leaves the draft and local folder intact");

        // 別のアプリが保存先に「標準」を追加した場合、取り込みを中止して下書きを残す。
        string external = Path.Combine(store.Folder, "external.json");
        string standard = Path.Combine(root, "standard.json");
        ProfileStore.SaveProfile(standard, Profile.New("標準"), false);
        File.Copy(standard, external);
        var failed = w.ImportAsync(standard);
        Click(w.DiscardChoice);
        Check(failed.Exception?.InnerException is IOException && w.Current == first && first.Changed("X") &&
            store.Load([]).Count == 2, "failed local write keeps the current draft even after discard was chosen");
        File.Delete(external);

        var imported = w.ImportAsync(source);
        Click(w.DiscardChoice);
        var copy = w.Current;
        var prefs = store.LoadSettings();
        var saved = store.Load(prefs.Order);
        Check(imported.IsCompletedSuccessfully && !copy.Dirty && !w.SaveButton.IsEnabled && w.ExportButton.IsEnabled &&
            copy.FileName == prefs.Selected && saved.Count == 2 && saved[1].FileName == copy.FileName &&
            saved[1].Original.SameAs(data with { Name = "画像編集 (2)" }), "import saves and selects a separate local profile");
        Check(saved[0].Original.SameAs(original.Original) && File.ReadAllBytes(source).SequenceEqual(bytes),
            "import does not overwrite the original profile or the selected JSON");

        File.WriteAllText(source, "{");
        Reject<InvalidDataException>(() => w.ImportAsync(source).GetAwaiter().GetResult(), "invalid import rejected");
        Check(w.Current == copy && store.Load([]).Count == 2, "invalid import preserves selection and file count");
        w.Close();
    }

    static void Theme(MainWindow w, ProfileStore store)
    {
        Click(w.ColorButton);
        string savedColor = store.LoadSettings().Color;
        w.HexField.Text = "##12345";
        Check(!w.ApplyColor.IsEnabled && w.ColorHint.Text.Length > 0, "invalid hex blocked");
        w.HexField.Text = "39ac97";
        Check(w.ApplyColor.IsEnabled && w.ColorPreview.Background is SolidColorBrush { Color.R: 57, Color.G: 172, Color.B: 151 },
            "six digit live color preview");
        Click(w.CancelColor);
        Check(store.LoadSettings().Color == savedColor, "cancel color without saving");
        Click(w.ColorButton);
        w.HexField.Text = "#b985f1";
        Click(w.ApplyColor);
        Check(store.LoadSettings().Color == "#B985F1" && !w.Current.Dirty && !w.Shade.IsVisible, "HEX automatically persisted");
        Click(w.ThemeButton);
        var themes = (StackPanel)w.ThemePanel.Child;
        Click((Button)themes.Children[1]);
        w.Width = w.MinWidth;
        w.Height = w.MinHeight;
        Pump();
        HitTargets(w);
        Check(store.LoadSettings().Theme == "light" && !w.Current.Dirty, "automatic theme save");
    }

    static void HitTargets(MainWindow w)
    {
        IInputElement? Hit(Point p)
        {
            var pt = w.Photo.TranslatePoint(new Point(p.X * w.Photo.ActualWidth / 1345,
                p.Y * w.Photo.ActualHeight / 804), w.Board);
            return w.Board.InputHitTest(pt);
        }

        var points = new Point[] {
            new(440,60), new(270,60), new(544,256), new(335,300), new(230,410),
            new(440,410), new(335,517), new(592,557), new(903,60), new(1075,60),
            new(800,256), new(1008,278), new(1141,410), new(875,410), new(1008,543), new(752,557)
        };
        Check(points.Select((p, i) => Hit(p) == w.Parts.Children[i + 1]).All(ok => ok),
            "16 hit targets at width " + w.Width);

        // 十字キー中央の各方向と、複数の輪郭が接する対角線・中心点。
        foreach (var (point, label) in new (Point, string)[] {
            (new(320,388), "↑"), (new(313,395), "←"), (new(358,426), "→"), (new(351,433), "↓"),
            (new(315.5,390.5), "←"), (new(335.5,410.5), "↓")
        })
        {
            Hit(point)?.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.MouseDownEvent });
            Check(w.CapturePane.IsVisible && w.TargetName.Text == label,
                $"D-pad click at {point} opens {label} at width {w.Width}");
            LeftClick(w, undo: false);
        }
    }

    static void LeftClick(MainWindow w, bool undo)
    {
        w.CaptureLeft(true, undo);
        w.CaptureLeft(false, undo);
    }

    static void NativeShortcuts(MainWindow w, PadButton a)
    {
        bool NativeKey(int vk, bool down, int scan = 0, bool extended = false) =>
            w.QueueAssignmentKey(vk, scan, (down ? 0 : 0x80) | (extended ? 1 : 0));
        Check(!NativeKey(0x5B, true), "Win passes through outside assignment");
        w.BeginCapture(a);
        Check(!NativeKey(0x11, false), "release of a key held before capture passes through");
        Check(NativeKey(0x5B, true) && NativeKey(0x5B, true) && NativeKey(0x45, true), "consume Win, repeat and E");
        Pump();
        Check(w.Shade.IsVisible && w.Keycaps.Children.Count == 2, "Win+E preview shows two keys");
        NativeKey(0x5B, false);
        Pump();
        Check(w.Shade.IsVisible && !w.Current.Dirty, "Win release waits for the other key");
        NativeKey(0x45, false);
        Pump();
        Check(w.Current.Draft.Bindings["A"].SequenceEqual(["MetaLeft", "KeyE"]) &&
            !w.Shade.IsVisible && !NativeKey(0x5B, true), "direct Win+E commits and ends suppression");
        void NativeChord(string[] expected, params int[] keys)
        {
            w.BeginCapture(a);
            foreach (int key in keys) NativeKey(key, true);
            foreach (int key in keys.Reverse()) NativeKey(key, false);
            Pump();
            Check(w.Current.Draft.Bindings["A"].SequenceEqual(expected), "native " + string.Join("+", expected));
        }
        NativeChord(["MetaRight"], 0x5C);
        NativeChord(["MetaLeft", "ShiftLeft", "KeyS"], 0x5B, 0xA0, 0x53);
        w.BeginCapture(a);
        NativeKey(0xA5, true);
        NativeKey(0x0D, true, 0x1C, true);
        NativeKey(0x0D, false, 0x1C, true);
        NativeKey(0xA5, false);
        Pump();
        Check(w.Current.Draft.Bindings["A"].SequenceEqual(["AltRight", "NumpadEnter"]), "native extended scan and right Alt");
        w.BeginCapture(a);
        NativeKey(0x5B, true);
        NativeKey(0x5B, false);
        LeftClick(w, undo: false);
        w.BeginCapture(a);
        Pump();
        Check(w.Shade.IsVisible && w.Current.Draft.Bindings["A"].SequenceEqual(["AltRight", "NumpadEnter"]),
            "discard queued keys on cancel and immediate reopen");
        LeftClick(w, undo: true);
    }

    static void KeyAssignments(MainWindow w, ProfileStore store)
    {
        void ClickWinButton(Button button)
        {
            // このテストは直接入力が使えない場合の画面を検証する。テスト窓のフォーカスに依存させない。
            w.WinOptions.Visibility = Visibility.Visible;
            Pump();
            var center = new Point(button.ActualWidth / 2, button.ActualHeight / 2);
            var hit = (UIElement)button.InputHitTest(center);
            foreach (var routed in new[] { Mouse.PreviewMouseDownEvent, Mouse.PreviewMouseUpEvent })
            {
                var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = routed };
                hit.RaiseEvent(e);
                Check(!e.Handled && w.Shade.IsVisible, button.Name + " passes " + routed.Name + " through cancel overlay");
            }
            Click(button);
        }
        void Shortcut(params Key[] keys)
        {
            var source = PresentationSource.FromVisual(w)!;
            foreach (var action in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                foreach (var key in keys)
                    w.Shade.RaiseEvent(new KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source,
                        Environment.TickCount, key) { RoutedEvent = action });
        }

        var a = Micro.Buttons.Single(b => b.Id == "A");
        NativeShortcuts(w, a);
        w.BeginCapture(a);
        Check(!w.ConfirmWin.IsEnabled, "cannot confirm empty Win selection");
        ClickWinButton(w.WinLeft);
        Check(w.Shade.IsVisible && w.ConfirmWin.IsEnabled, "select Win without dismissing capture");
        ClickWinButton(w.ConfirmWin);
        Check(!w.Shade.IsVisible && w.Current.Draft.Bindings["A"].SequenceEqual(["MetaLeft"]), "Win alone");
        w.BeginCapture(a);
        ClickWinButton(w.WinRight);
        Shortcut(Key.E);
        Check(!w.Shade.IsVisible && w.Current.Draft.Bindings["A"].SequenceEqual(["MetaRight", "KeyE"]),
            "right Win with physical E");
        w.BeginCapture(a);
        Click(w.WinLeft);
        LeftClick(w, undo: false);
        Check(w.Current.Draft.Bindings["A"].SequenceEqual(["MetaRight", "KeyE"]), "cancel Win selection");
        w.BeginCapture(a);
        Shortcut(Key.RWin);
        Check(w.Current.Draft.Bindings["A"].SequenceEqual(["MetaRight"]), "physical Win without lingering selection");
        w.BeginCapture(a);
        LeftClick(w, undo: true);
        w.BeginCapture(a);
        Pump();
        Check(!w.UndoButton.IsVisible, "no undo on clean binding");
        Shortcut(Key.LeftCtrl, Key.Z);
        Pump();
        Check(w.Current.Changed("A") && w.SaveButton.IsEnabled && !w.ExportButton.IsEnabled && !w.Shade.IsVisible, "capture shortcut");
        w.BeginCapture(a);
        Pump();
        Check(w.UndoButton.IsVisible && w.UndoLabel.Text == "G に戻す", "one-button restore shown");
        w.CaptureLeft(true, true); w.CaptureLeft(false, false);
        w.CaptureLeft(true, false); w.CaptureLeft(false, true);
        Check(w.Shade.IsVisible && w.Current.Changed("A"), "both crossings leave capture open");
        LeftClick(w, undo: false);
        Check(!w.Shade.IsVisible && w.Current.Changed("A"), "cancel preserves change");
        w.BeginCapture(a);
        LeftClick(w, undo: true);
        Check(!w.Current.Dirty && !w.Shade.IsVisible, "left click restores original");
        w.BeginCapture(a);
        Pump();
        void RightDown() => w.Shade.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
        RightDown();
        w.UpdateHold(true, TimeSpan.FromMilliseconds(999));
        Check(!w.Current.Dirty && w.CaptureProgress.Width > 300, "hold progress below threshold");
        w.UpdateHold(false, TimeSpan.FromMilliseconds(999));
        Check(w.Shade.IsVisible && !w.Current.Dirty && w.CaptureProgress.Width == 0, "early release cancels");
        RightDown();
        w.UpdateHold(true, TimeSpan.FromMilliseconds(1));
        Check(!w.Current.Dirty, "no cumulative hold");
        w.UpdateHold(true, TimeSpan.FromSeconds(1));
        Check(w.Current.Dirty && w.Current.Draft.Bindings["A"].Length == 0 && !w.Shade.IsVisible,
            "one second unassigns instead of resetting");
        w.BeginCapture(a);
        Shortcut(Key.A, Key.B, Key.C, Key.D);
        w.BeginOrder(a);
        Check(w.KeyList.Children.Count == 4 && MainWindow.DropIndex(4, 171, 49) == 3 &&
            MainWindow.DropIndex(4, 24, 49) == 0, "drag endpoints");
        Click(w.CancelOrder);
        Click(w.SaveButton);
        Check(!w.Current.Dirty && w.ExportButton.IsEnabled, "save in window");
        Click(w.ResetButton);
        Click(w.CancelChoice);
        Check(!w.Current.Dirty, "cancel reset");
        Click(w.ResetButton);
        Click(w.ConfirmChoice);
        Check(w.Current.Dirty && w.Current.Draft.Bindings["A"].SequenceEqual(["KeyG"]) &&
            store.Load([]).Any(s => s.Draft.Bindings["A"].Length == 4), "reset only draft");
        Click(w.SaveButton);
    }

    static void ProfileActions(MainWindow w, ProfileStore store)
    {
        void ClickAction(int row, string label)
        {
            Click(w.ProfilesButton);
            var box = (Grid)w.ProfileList.Children[row];
            var actions = box.Children.OfType<StackPanel>().Single();
            Click(actions.Children.OfType<Button>().Single(b => Equals(b.ToolTip, label)));
        }
        void ContextAction(int row, string title)
        {
            Click(w.ProfilesButton);
            var menu = ((Grid)w.ProfileList.Children[row]).ContextMenu!;
            var item = menu.Items.Cast<MenuItem>().Single(m => Equals(m.Header, title));
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump();
        }
        var slot = w.Current;
        var file = Path.Combine(store.Folder, slot.FileName);
        slot.Draft.Bindings["X"] = ["KeyP"];
        ClickAction(0, "名前を変更");
        Check(w.NameField.Text == slot.Draft.Name && !w.ConfirmChoice.IsEnabled, "rename starts with current name");
        w.NameField.Text = "  画像編集  ";
        Check(!w.ConfirmChoice.IsEnabled, "duplicate rename blocked");
        w.NameField.Text = "  イラスト  ";
        Click(w.ConfirmChoice);
        var saved = ProfileStore.Read(file);
        Check(slot.Dirty && slot.Changed("X") && saved.SameAs(slot.Original) && saved.Name == "イラスト" &&
            w.ProfileName.Text == "イラスト" && w.SaveButton.IsEnabled, "rename preserves unsaved keys and saved data");
        ContextAction(0, "複製");
        Check(w.NameField.Text == slot.Draft.Name && w.NameField.SelectedText == slot.Draft.Name &&
            !w.ConfirmChoice.IsEnabled && w.NameHint.Text == "", "copy starts with selected source name, requires new title");
        w.NameField.Text = "   ";
        Check(!w.ConfirmChoice.IsEnabled, "blank copy title blocked");
        w.NameField.Text = " 画像編集 ";
        Check(!w.ConfirmChoice.IsEnabled, "existing copy title blocked");
        Click(w.CancelChoice);
        Check(store.Load([]).Count == 2 && slot.Dirty, "cancel copy keeps profiles unchanged");
        ContextAction(0, "複製");
        w.NameField.Text = " 予備 ";
        Click(w.ConfirmChoice);
        var copies = store.Load(store.LoadSettings().Order);
        Check(copies.Count == 3 && copies[1].Original.SameAs(slot.Draft with { Name = "予備" }) &&
            copies[1].FileName != slot.FileName && w.Current == slot && slot.Dirty && ProfileStore.Read(file).SameAs(saved),
            "duplicate saves draft next to source without changing the original or current edits");
        ContextAction(1, "タイトルの編集");
        Check(w.NameField.Text == "予備", "context rename targets the clicked profile");
        w.NameField.Text = "複製後";
        Click(w.ConfirmChoice);
        Check(store.Load([]).Any(s => s.Original.Name == "複製後") && slot.Dirty && w.Current == slot,
            "context rename on another row keeps selection");
        ContextAction(1, "削除");
        Check(w.Question.Text.Contains("複製後") && store.Load([]).Count == 3, "context delete waits for confirmation");
        Click(w.CancelChoice);
        Check(store.Load([]).Count == 3, "cancel context delete");
        ContextAction(1, "削除");
        Click(w.ConfirmChoice);
        Check(store.Load([]).Count == 2 && slot.Dirty && w.Current == slot, "confirmed context delete removes only the target");
        ClickAction(1, "削除");
        Click(w.ConfirmChoice);
        Check(store.Load([]).Count == 1 && w.Current == slot && slot.Dirty, "delete another row leaves draft and selection");
        ClickAction(0, "削除");
        Check(w.Detail.Text.Contains("未保存") && File.Exists(file), "deleting a dirty profile warns first");
        Click(w.ConfirmChoice);
        Check(!File.Exists(file) && w.Current.IsNew && w.Current.Draft.Name == "標準" &&
            store.LoadSettings().Order.Length == 1, "last removal provides a new unsaved default");
        Click(w.SaveButton);
        var original = w.Current;
        ContextAction(0, "複製");
        w.NameField.Text = "標準 2";
        Click(w.ConfirmChoice);
        Check(w.Current != original && w.Current.Draft.Name == "標準 2" && !w.Current.Dirty && w.ExportButton.IsEnabled &&
            store.LoadSettings().Selected == w.Current.FileName, "select the saved duplicate when the current profile is clean");
        w.Current.Draft.Bindings["A"][0] = "KeyY";
        Check(original.Draft.Bindings["A"][0] == "KeyG" && original.Original.Bindings["A"][0] == "KeyG",
            "duplicate key arrays are independent");
        ContextAction(1, "削除");
        Click(w.ConfirmChoice);
        Check(w.Current == original && store.Load([]).Count == 1, "deleting duplicate leaves original intact");
    }
}
