using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Windows.Devices.Enumeration;

namespace MicroManager.Tests;

static partial class Program
{
    sealed class Service(bool ff10) : IDisposable
    {
        public bool Matches => ff10;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    static void ServiceLookup()
    {
        var direct = new Service(true);
        var other = new Service(false);
        var ff10 = new Service(true);
        var calls = new List<bool>();
        Service Find(Service[] first, Service[] all, bool error = false)
        {
            calls.Clear();
            return BleLink.FindServiceAsync<Service>(full =>
            {
                calls.Add(full);
                if (error) throw new IOException("GATT error");
                return Task.FromResult<IReadOnlyList<Service>>(full ? all : first);
            }, s => s.Matches).GetAwaiter().GetResult();
        }
        Check(Find([direct], []) == direct && calls.SequenceEqual([false]), "direct FF10 hit");
        Check(Find([], [other, ff10]) == ff10 && calls.SequenceEqual([false, true]) &&
            !ff10.Disposed && other.Disposed, "full discovery once, dispose unrelated services");
        Reject<IOException>(() => Find([], []), "FF10 still missing");
        Check(calls.Count == 2, "no retry loop");
        Reject<IOException>(() => Find([direct, ff10], []), "ambiguous FF10");
        Check(calls.Count == 1 && direct.Disposed && ff10.Disposed, "ambiguous services released");
        Reject<IOException>(() => Find([], [], true), "direct lookup error");
        Check(calls.Count == 1, "GATT error not treated as empty result");
    }

    sealed class TestBluetooth : IMicroBluetooth
    {
        public static readonly MicroCandidate First = new("cfg/1", "0000000014BC", -54);
        public static readonly MicroCandidate Second = new("cfg/2", "00000000B9D6", -69);
        public static readonly MicroCandidate KeyboardA = new("kbd/1", "00000000A7C2", -56);
        public static readonly MicroCandidate KeyboardB = new("kbd/2", "000000003E91", -66);
        public MicroCandidate[] Devices = [First];
        public MicroCandidate[] Keys = [KeyboardA];
        public List<string> Connections = [];
        public List<string> Pairings = [];
        public TaskCompletionSource<MicroCandidate[]>? Delayed;
        public TaskCompletionSource<DevicePairingResultStatus>? Pairing;
        public TaskCompletionSource<MicroCandidate[]>? SettingsScan;
        public Task Permission = Task.CompletedTask;
        public int Scans, KeyboardScans;
        public byte ModeValue = 2;
        public DevicePairingResultStatus Result = DevicePairingResultStatus.Paired;
        public bool Failure = true;
        public bool Off;
        public byte[] Settings = new byte[MicroProtocol.Size];
        public Device? Controller;

        public Task<MicroCandidate[]> FindSettingsAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Scans);
            return Off ? throw new BluetoothUnavailableException("radio off") : SettingsScan?.Task ?? Task.FromResult(Devices);
        }

        public Task<IConnectedMicro> ConnectAsync(MicroCandidate target, CancellationToken ct)
        {
            Connections.Add(target.Id);
            if (Failure) throw new IOException("設定サービス FF10 が見つかりません。");
            Controller = new Device(Settings) { ConfigAllowed = Permission, ModeValue = ModeValue };
            return Task.FromResult<IConnectedMicro>(Controller);
        }

        public Task<MicroCandidate[]> FindPairedKeyboardsAsync(CancellationToken ct) =>
            Task.FromResult(Keys.Where(k => k.Paired).ToArray());

        public Task<MicroCandidate[]> FindKeyboardsAsync(IProgress<int> count, CancellationToken ct)
        {
            Interlocked.Increment(ref KeyboardScans);
            count.Report(Delayed != null ? 1 : Keys.Length);
            return Delayed?.Task ?? Task.FromResult(Keys);
        }

        public Task<DevicePairingResultStatus> PairAsync(MicroCandidate target, CancellationToken ct)
        {
            Pairings.Add(target.Id);
            return Pairing?.Task ?? Task.FromResult(Result);
        }
    }

    static void Tick(MainWindow window)
    {
        var task = window.CheckConnectionAsync();
        Until(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
        Pump();
    }

    static void AutoConnect(ProfileStore store)
    {
        var radio = new TestBluetooth { Devices = [], Keys = [] };
        var w = OpenWindow(store, radio);
        var a = TestBluetooth.KeyboardA;
        Tick(w);
        Tick(w);
        Check(radio.Scans == 2 && !w.Shade.IsVisible && w.Bluetooth.IsEnabled && radio.Pairings.Count == 0,
            "silent repeat discovery without user action");
        foreach (var key in new[] { a with { Paired = true }, a with { CanPair = false }, a with { Present = false } })
        {
            radio.Keys = [key];
            Tick(w);
        }
        Check(radio.Pairings.Count == 0, "no background registration of paired, ineligible or offline input");
        radio.Devices = [TestBluetooth.First];
        radio.Delayed = new();
        Tick(w);
        Tick(w);
        Check(radio.Pairings.Count == 0 && !w.Shade.IsVisible, "no provisional auto-pair before enumeration completes");
        radio.Delayed.SetResult([a]);
        radio.Delayed = null;
        radio.Keys = [a];
        Until(() => radio.Pairings.Count == 1);
        Tick(w);
        Check(radio.Pairings.SequenceEqual([a.Id]) && !w.Lamp.IsVisible && !w.SyncButton.IsEnabled,
            "single keyboard pairs automatically once, settings still required");

        radio.Failure = false;
        radio.ModeValue = 1;
        Tick(w);
        Check(w.ModeHint.IsVisible && !w.Shade.IsVisible && radio.Controller!.States.Count == 0,
            "non-K device shows a nonmodal switch diagram before settings requests");
        Click(w.DismissMode);
        Tick(w);
        Check(!w.ModeHint.IsVisible && w.Board.IsEnabled, "dismiss remains effective while non-K");

        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        radio.Permission = allow.Task;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(radio.Settings.AsSpan(8), 0x20200911);
        radio.Settings = MicroProtocol.Apply(radio.Settings, w.Current.Draft);
        radio.ModeValue = 2;
        var connecting = w.CheckConnectionAsync();
        Until(() => w.HeartHint.IsVisible);
        var device = radio.Controller!;
        Check(w.HeartRing.IsVisible && !w.Lamp.IsVisible && device.States.SequenceEqual([1]) &&
            device.Pages == 0 && !w.SyncButton.IsEnabled, "config state on waits for heart permission before reading");
        Check(w.PermissionLamp.IsVisible &&
            w.PermissionLamp.Fill is System.Windows.Media.SolidColorBrush { Color: { R: 0x9F, G: 0xD8, B: 0xFA } },
            "permission indicator is cyan");
        foreach (var opacity in new[] { 1, 0, 1 })
            Until(() => w.PermissionLamp.IsVisible && w.PermissionLamp.Opacity == opacity);
        allow.SetResult();
        Until(() => connecting.IsCompleted);
        Check(!w.HeartHint.IsVisible && !w.PermissionLamp.IsVisible && w.Lamp.IsVisible && w.Photo.Opacity == 1 &&
            !w.SyncButton.IsEnabled && device.States.SequenceEqual([1, 0]) && device.Pages == 4 && device.Writes == 0,
            "heart approval completes read only");
        Check(w.SyncLabel.Text == "本体と一致しています", "matching draft disables sync on connection");
        Click(w.SyncButton);
        Check(device.Pages == 4 && device.Commits == 0 && !w.Shade.IsVisible, "no work even if disabled sync is invoked");

        var star = Micro.Buttons.Single(b => b.Id == "Star");
        void AssignStar()
        {
            w.BeginCapture(star);
            w.QueueAssignmentKey(0x41, 0x1E, 0);
            w.QueueAssignmentKey(0x41, 0x1E, 0x80);
            Pump();
        }
        AssignStar();
        Check(w.SyncButton.IsEnabled && w.SyncLabel.Text == "本体に同期" && w.SaveButton.IsEnabled, "edit enables sync");
        w.BeginCapture(star);
        LeftClick(w, undo: true);
        Check(!w.SyncButton.IsEnabled && !w.Current.Dirty, "undo refreshes sync without re-reading");

        bool Highlighted(int mask) => Micro.Buttons.Select((button, i) =>
        {
            bool pressed = (mask & button.Mask) != 0;
            var part = (System.Windows.Shapes.Path)w.Parts.Children[i + 1];
            var row = (Border)(i < 8 ? w.LeftRows : w.RightRows).Children[i % 8];
            return ReferenceEquals(part.Fill, w.FindResource("PressFill")) == pressed &&
                ReferenceEquals(row.Background, w.FindResource("Accent")) == pressed;
        }).All(match => match);
        void Press(int mask)
        {
            device.Press(mask);
            Pump();
            Check(Highlighted(mask), $"physical buttons and assignments match mask 0x{mask:X}");
        }
        foreach (var button in Micro.Buttons) Press(button.Mask);
        Press(0x12200); // Up、A、未割り当ての ★
        Check(!w.Current.Dirty && device.Writes == 0, "physical buttons do not edit the draft");
        Press(0x2000);
        Press(0);

        AssignStar();
        Click(w.SaveButton);
        Check(!w.Current.Dirty && w.SyncButton.IsEnabled, "local save alone does not mark the controller synced");
        Click(w.ResetButton);
        Click(w.ConfirmChoice);
        Check(w.Current.Dirty && w.SaveButton.IsEnabled && !w.SyncButton.IsEnabled, "unsaved draft matches controller independently of disk");
        w.BeginCapture(star);
        LeftClick(w, undo: true);
        Click(w.SyncButton);
        Until(() => device.Commits == 1 && w.Bluetooth.IsEnabled);
        Check(!w.SyncButton.IsEnabled && w.SyncLabel.Text == "本体と一致しています" && device.Writes == 4,
            "verified write disables sync immediately");

        Press(0x2000);
        w.Current.Draft.Bindings["X"] = ["KeyA"];
        device.ModeValue = 0;
        using var release = new ManualResetEventSlim();
        device.DelayDisposal = release;
        Tick(w);
        Until(() => device.DisposalThread != 0);
        Check(Highlighted(0), "mode change clears held buttons");
        Check(device.DisposalThread != Environment.CurrentManagedThreadId && w.ModeHint.IsVisible && !w.Lamp.IsVisible &&
            !w.SyncButton.IsEnabled && w.Current.Changed("X") && w.Board.IsEnabled, "K to other mode with blocked disposal stays responsive");
        release.Set();

        CheckSwitchDiagram(w);
        radio.Devices = [TestBluetooth.Second];
        Tick(w);
        Check(w.SelectMicro.IsVisible && radio.Controller == device, "no silent replacement of disconnected device");
        radio.Devices = [TestBluetooth.Second, TestBluetooth.First];
        Tick(w);
        Check(!w.ModeHint.IsVisible && w.Lamp.IsVisible && radio.Connections.Last() == TestBluetooth.First.Id &&
            w.Current.Changed("X") && radio.Controller!.Writes == 0, "reconnect original settings target, no sync or draft loss");
        device.Press(0x10);
        Pump();
        Check(Highlighted(0), "ignore late input from the old session");
        device = radio.Controller!;
        device.DelayedMode = new();
        var probing = w.CheckConnectionAsync();
        Until(() => device.ModeQueries == 2);
        device.Drop();
        Until(() => probing.IsCompleted);
        Check(!w.Lamp.IsVisible && w.ModeHint.IsVisible && w.Bluetooth.IsEnabled, "drop interrupts a stuck mode query");
        device.DelayedMode.SetResult([]);
        Tick(w);
        Check(w.Lamp.IsVisible && !w.ModeHint.IsVisible, "stale mode reply cannot disconnect the next session");
        w.Current.Undo("X");
        Click(w.Bluetooth);
        int scans = radio.Scans;
        Tick(w);
        Check(radio.Scans == scans && !w.Lamp.IsVisible, "explicit disconnect pauses automatic reconnection");
        w.Close();
        CheckPairingOrder(store, radio.Settings);
        CheckHiddenKeyboard(store, radio.Settings);
        CheckAutomaticSelection(store);
        CheckProfileSwitch(store, radio.Settings);
    }

    static void CheckHiddenKeyboard(ProfileStore store, byte[] settings)
    {
        var radio = new TestBluetooth { Failure = false, Settings = settings, Delayed = new() };
        var w = OpenWindow(store, radio);
        Tick(w);
        Until(() => radio.KeyboardScans == 1);
        var first = radio.Controller!;
        var scan = radio.Delayed;
        radio.Delayed = new();
        scan.SetResult([]); // 80EL の接続後、列挙完了前に入力側の候補が消える。
        Until(() => radio.KeyboardScans == 2);
        Tick(w);
        Check(!w.Lamp.IsVisible && !w.SyncButton.IsEnabled && radio.Connections.Count == 1 &&
            radio.Pairings.Count == 0, "keep 80EL released throughout the second keyboard scan");
        radio.Delayed.SetResult([TestBluetooth.KeyboardA]);
        Until(() => radio.Pairings.Count == 1 && w.Bluetooth.IsEnabled);
        Tick(w);
        Check(w.Lamp.IsVisible && radio.Connections.SequenceEqual(["cfg/1", "cfg/1"]) &&
            first.Writes == 0 && radio.Controller is { Pages: 4, Writes: 0 },
            "reconnect original settings after the hidden keyboard pairs without syncing");
        w.Close();

        radio = new TestBluetooth { Failure = false, Settings = settings, Delayed = new() };
        w = OpenWindow(store, radio);
        Tick(w);
        Until(() => radio.KeyboardScans == 1);
        radio.Delayed.SetResult([]);
        Until(() => radio.KeyboardScans == 2);
        Pump();
        Tick(w);
        Tick(w);
        Check(w.Lamp.IsVisible && radio.Connections.Count == 2 && radio.Pairings.Count == 0,
            "a disappearing keyboard cannot cause repeated settings disconnects");
        w.Close();
    }

    static void CheckPairingOrder(ProfileStore store, byte[] settings)
    {
        var a = TestBluetooth.KeyboardA;
        var radio = new TestBluetooth { Failure = false, Settings = settings, Keys = [] };
        var w = OpenWindow(store, radio);
        w.Width = w.MinWidth;
        w.Height = w.MinHeight;
        Tick(w);
        Until(() => radio.KeyboardScans == 1);
        Check(w.Lamp.IsVisible && w.SelectMicro.IsVisible && !w.Shade.IsVisible && w.Status.Text.Contains("丸いボタン"),
            "settings first keeps looking for the keyboard without blocking editing");
        Check(w.SelectMicro.TranslatePoint(new Point(w.SelectMicro.ActualWidth, 0), w.Main).X <= w.Main.ActualWidth &&
            w.Status.ActualHeight <= 72, "keyboard instructions fit at minimum window size");
        radio.Keys = [a];
        Tick(w);
        Until(() => radio.Pairings.Count == 1);
        Tick(w);
        Check(radio.Pairings.SequenceEqual([a.Id]) && radio.Connections.Count == 1 &&
            w.Lamp.IsVisible && radio.Controller is { Pages: 4, Writes: 0 },
            "late keyboard pairs once without reconnecting or writing settings");
        w.Close();

        radio = new TestBluetooth { Devices = [], Failure = false, Settings = settings, Pairing = new() };
        w = OpenWindow(store, radio);
        Tick(w);
        Until(() => radio.Pairings.Count == 1);
        radio.Devices = [TestBluetooth.First];
        Tick(w);
        radio.Pairing.SetResult(DevicePairingResultStatus.Paired);
        Until(() => w.Bluetooth.ToolTip.ToString()!.Contains("登録済み"));
        Check(w.Lamp.IsVisible && radio.Pairings.Count == 1 && !w.Shade.IsVisible,
            "settings success preserves an in-flight Windows pairing");
        w.Close();

        radio = new TestBluetooth { Failure = false, Settings = settings, Pairing = new() };
        w = OpenWindow(store, radio);
        Tick(w);
        Until(() => radio.Pairings.Count == 1);
        radio.Controller!.Drop();
        Until(() => !w.Lamp.IsVisible);
        Check(!w.ModeHint.IsVisible, "pair button disconnect does not prompt for another power cycle");
        radio.Keys = [a with { Paired = true, Connected = true }];
        radio.Pairing.SetResult(DevicePairingResultStatus.Paired);
        Until(() => w.Bluetooth.IsEnabled);
        Tick(w);
        Check(w.Lamp.IsVisible && !w.SelectMicro.IsVisible && radio.Pairings.Count == 1 &&
            radio.Connections.Count == 2, "reconnect after Windows pairs during the temporary 80EL drop");
        w.Close();

        radio = new TestBluetooth { Devices = [], Keys = [a with { Paired = true, CanPair = false }] };
        w = OpenWindow(store, radio);
        Tick(w);
        Click(w.Bluetooth);
        Until(() => w.Guide.IsVisible);
        Check(!w.Guide.AddKeyboard.IsVisible && w.Guide.Heading.Text.Contains("登録済み") && radio.Pairings.Count == 0,
            "keyboard first with missing 80EL never prompts for re-registration");
        Click(w.Guide.Dismiss);
        radio.Devices = [TestBluetooth.First];
        radio.Failure = false;
        radio.Settings = settings;
        Tick(w);
        Check(w.Lamp.IsVisible && !w.Shade.IsVisible && radio.Pairings.Count == 0,
            "keyboard first retries settings automatically");
        Click(w.SelectMicro);
        Check(w.Lamp.IsVisible && w.Guide.Settings.IsVisible && !w.Guide.AddKeyboard.IsVisible &&
            !w.Guide.PairMark.IsVisible, "offline registration offers Windows help without pairing again");
        Click(w.Guide.Dismiss);
        radio.Keys = [a with { Paired = true, Connected = true }];
        int scans = radio.KeyboardScans;
        Tick(w);
        Until(() => !w.SelectMicro.IsVisible);
        Check(w.Bluetooth.ToolTip.ToString()!.Contains("接続済み") && radio.KeyboardScans == scans,
            "connected keyboard skips discovery and hides pairing help");
        w.Close();

        radio = new TestBluetooth { Failure = false, Settings = settings, Devices = [], Keys = [a, TestBluetooth.KeyboardB] };
        w = OpenWindow(store, radio);
        Tick(w);
        Until(() => w.SelectMicro.IsVisible);
        radio.Devices = [TestBluetooth.First];
        Tick(w);
        Click(w.SelectMicro);
        Check(w.Lamp.IsVisible && w.Guide.Candidates.Children.Count == 2 && radio.Pairings.Count == 0,
            "settings success preserves ambiguous keyboard selection");
        ((RadioButton)((Border)w.Guide.Candidates.Children[1]).Child).IsChecked = true;
        Click(w.Guide.Next);
        Until(() => !w.Guide.IsVisible);
        Check(w.Lamp.IsVisible && radio.Pairings.SequenceEqual([TestBluetooth.KeyboardB.Id]) &&
            radio.Connections.Count == 1, "manual keyboard selection keeps the original settings session");
        w.Close();

        radio = new TestBluetooth { Failure = false, Settings = settings, Delayed = new() };
        w = OpenWindow(store, radio);
        Tick(w);
        Until(() => radio.KeyboardScans == 1);
        Click(w.Bluetooth);
        radio.Delayed.SetResult([a]);
        Tick(w);
        Check(!w.SelectMicro.IsVisible && !w.Lamp.IsVisible && radio.Pairings.Count == 0,
            "explicit pause discards late keyboard discovery");
        w.Close();

        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        radio = new TestBluetooth { Failure = false, Settings = settings, Devices = [], Delayed = new(),
            Permission = allow.Task, Result = DevicePairingResultStatus.PairingCanceled };
        w = OpenWindow(store, radio);
        Tick(w);
        Until(() => radio.KeyboardScans == 1);
        radio.Devices = [TestBluetooth.First];
        var reading = w.CheckConnectionAsync();
        Until(() => w.HeartHint.IsVisible);
        radio.Delayed.SetResult([a]);
        Pump();
        Check(radio.Pairings.Count == 0, "defer pairing during heart permission");
        allow.SetResult();
        Until(() => reading.IsCompleted && radio.Pairings.Count == 1 && w.SelectMicro.IsEnabled);
        Tick(w);
        Check(radio.KeyboardScans == 1 && w.Lamp.IsVisible, "retain discovery across permission and honor cancellation");
        radio.Delayed = new();
        Click(w.SelectMicro);
        Until(() => w.Guide.PairMark.IsVisible);
        Check(!w.Guide.Step.IsVisible && !w.Lamp.IsVisible, "retry goes directly to the pairing button with 80EL released");
        Click(w.Guide.Dismiss);
        Tick(w);
        Check(w.Lamp.IsVisible && radio.Pairings.Count == 1, "cancel restores settings without another pairing request");
        w.Close();
    }

    static void CheckSwitchDiagram(MainWindow w)
    {
        double DiagramWidth(double width, double height)
        {
            w.Width = width;
            w.Height = height;
            Pump();
            var picture = w.ModePicture;
            var origin = picture.TranslatePoint(new Point(), w.ModeHint);
            var bottom = w.DismissMode.TranslatePoint(new Point(0, w.DismissMode.ActualHeight), w.ModeHint);
            Check(picture.ActualHeight > 0 && Math.Abs(picture.ActualWidth - picture.ActualHeight * 1276 / 491) < 1 &&
                Math.Abs(origin.X * 2 + picture.ActualWidth - w.ModeHint.ActualWidth) < 1 &&
                origin.Y >= 0 && bottom.Y <= w.ModeHint.ActualHeight + 1, $"switch diagram fits at {width} x {height}");
            return picture.ActualWidth;
        }
        double normal = DiagramWidth(1060, 735);
        double wide = DiagramWidth(1440, 735);
        double shortWindow = DiagramWidth(1440, w.MinHeight);
        double small = DiagramWidth(w.MinWidth, w.MinHeight);
        Check(wide > normal && small < normal && shortWindow < wide, "switch diagram follows width and height while open");
    }

    static void CheckAutomaticSelection(ProfileStore store)
    {
        var a = TestBluetooth.KeyboardA;
        var cancel = new TestBluetooth { Result = DevicePairingResultStatus.PairingCanceled };
        var other = OpenWindow(store, cancel, autoStart: true);
        Until(() => cancel.Pairings.Count == 1);
        Pump();
        Tick(other);
        Check(cancel.Scans >= 2 && cancel.KeyboardScans == 1 && !other.Shade.IsVisible,
            "startup automatic pairing respects Windows cancellation and continues settings scans");
        other.Close();

        var multi = new TestBluetooth { Devices = [], Keys = [a, TestBluetooth.KeyboardB] };
        var choose = OpenWindow(store, multi);
        Tick(choose);
        Until(() => choose.SelectMicro.IsVisible);
        multi.Keys = [a];
        Tick(choose);
        Check(choose.SelectMicro.IsVisible && multi.Pairings.Count == 0 && multi.KeyboardScans == 1,
            "no implicit selection after multiple keyboards");
        Click(choose.SelectMicro);
        Check(choose.Guide.Candidates.Children.Count == 2 && !choose.Guide.Next.IsEnabled, "explicit keyboard selection");
        Click(choose.Guide.Dismiss);
        multi.Devices = [TestBluetooth.First, TestBluetooth.Second];
        Tick(choose);
        multi.Devices = [TestBluetooth.First];
        Tick(choose);
        Check(choose.SelectMicro.IsVisible && multi.Connections.Count == 0, "ambiguous 80EL stays pending until selection");
        Click(choose.SelectMicro);
        Check(choose.Guide.Candidates.Children.Count == 1 && !choose.Guide.Next.IsEnabled, "confirm remaining settings target");
        Click(choose.Guide.Dismiss);
        choose.Close();
    }

    static void CheckProfileSwitch(ProfileStore store, byte[] settings)
    {
        var switchStore = new ProfileStore(Path.Combine(store.Folder, "switch-test"));
        var same = Slot.Create(Profile.New("別の名前"));
        var different = Slot.Create(Profile.New("キーが違う"));
        different.Draft.Bindings["Star"] = ["KeyQ"];
        switchStore.Save(same);
        switchStore.Save(different);
        switchStore.SaveSettings(new Preferences { Selected = same.FileName, Order = [same.FileName, different.FileName] });
        var swapRadio = new TestBluetooth { Failure = false, Settings = settings };
        var swap = OpenWindow(switchStore, swapRadio);
        Tick(swap);
        void Select(int index)
        {
            Click(swap.ProfilesButton);
            Click((Button)((Grid)swap.ProfileList.Children[index]).Children[0]);
        }
        Check(!swap.SyncButton.IsEnabled && swap.Lamp.IsVisible, "same bindings under another name");
        Select(1);
        Check(swap.SyncButton.IsEnabled && !swap.Current.Dirty, "different saved profile enables sync");
        Select(0);
        Check(!swap.SyncButton.IsEnabled && swap.SyncLabel.Text == "本体と一致しています" &&
            swapRadio.Controller is { Pages: 4, Writes: 0 }, "profile changes update sync without any device traffic");
        swap.Close();
    }

    static void PairingGuide(ProfileStore store)
    {
        var radio = new TestBluetooth();
        var w = OpenWindow(store, radio);
        var guide = w.Guide;
        void Start()
        {
            Click(w.Bluetooth);
            Until(() => guide.AddKeyboard.IsVisible);
            Click(guide.AddKeyboard);
            Click(guide.Next);
            Click(guide.Next);
        }
        void Select(int index)
        {
            var row = (Border)guide.Candidates.Children[index];
            ((RadioButton)row.Child).IsChecked = true;
            Click(guide.Next);
        }

        var a = TestBluetooth.KeyboardA;
        var b = TestBluetooth.KeyboardB;
        Check(WindowsBluetooth.CreateKeyboardWatcher().Status == DeviceWatcherStatus.Created,
            "Windows accepts keyboard watcher query, no discovery started");
        var cached = b with { Paired = true, Present = false };
        Check(WindowsBluetooth.Available([a, cached]).SequenceEqual([a]), "ignore offline registrations when a device is present");
        Check(WindowsBluetooth.Available([cached]).SequenceEqual([cached]), "cached registration retained when alone");
        var duplicate = b with { Address = "00000001A7C2" };
        Check(a.Label([a, duplicate]) != duplicate.Label([a, duplicate]), "suffix collision");
        w.Current.Draft.Bindings["X"] = ["KeyB", "KeyC"];
        var original = w.Current.Original.Copy();
        Click(w.Bluetooth);
        Until(() => guide.AddKeyboard.IsVisible);
        Check(guide.Reason.Text.Contains("FF10") && radio.Pairings.Count == 0, "FF10 failure requires explicit keyboard choice");
        Click(guide.AddKeyboard);
        Check(guide.ModeMark.IsVisible, "K diagram");
        Click(guide.Next);
        Check(guide.Front.IsVisible && !guide.PermissionLamp.IsVisible, "home diagram is unlit outside permission wait");
        Click(guide.Dismiss);
        Check(guide.ModeMark.IsVisible, "back before discovery");
        Click(guide.Next);
        radio.Delayed = new();
        Click(guide.Next);
        Until(() => guide.WorkLabel.Text.Contains("ほかの"));
        Check(guide.PairMark.IsVisible && radio.Pairings.Count == 0,
            "one provisional result does not start pairing");
        radio.Delayed.SetResult([a, b]);
        Until(() => guide.Candidates.Children.Count == 2);
        Check(!guide.Next.IsEnabled && radio.Pairings.Count == 0,
            "second result before enumeration completes");
        radio.Delayed = null;
        radio.Keys = [a, b];
        Click(guide.SearchAgain);
        Check(!guide.Next.IsEnabled && radio.Pairings.Count == 0 && guide.Candidates.Children.Count == 2,
            "rescan without auto-selecting either keyboard");
        radio.Failure = false;
        radio.Devices = [TestBluetooth.Second, TestBluetooth.First];
        var permission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        radio.Permission = permission.Task;
        Select(1);
        Until(() => guide.PermissionLamp.IsVisible);
        Check(guide.Dismiss.Content?.ToString() == "キャンセル" && !w.Lamp.IsVisible,
            "manual connection guide shows the same cyan lamp and allows cancellation");
        permission.SetResult();
        Until(() => !w.Shade.IsVisible);
        Check(radio.Pairings.SequenceEqual([b.Id]) && radio.Connections.SequenceEqual(["cfg/1", "cfg/1"]),
            "chosen keyboard, previous settings target, exactly one reconnect");
        Check(!w.PermissionLamp.IsVisible && w.Lamp.IsVisible && w.SyncButton.IsEnabled &&
            radio.Controller is { Writes: 0, Commits: 0 },
            "success closes guide without auto-sync");
        Check(w.Current.Original.SameAs(original) && w.Current.Changed("X"), "unsaved profile survives reconnect");
        Click(w.Bluetooth);

        radio.Failure = true;
        radio.Devices = [TestBluetooth.First];
        radio.Pairings.Clear();
        radio.Connections.Clear();
        radio.Keys = [a];
        Start();
        Until(() => guide.Settings.IsVisible);
        Check(radio.Pairings.SequenceEqual([a.Id]) && radio.Connections.Count == 2 && !w.Lamp.IsVisible &&
            !w.SyncButton.IsEnabled && !guide.AddKeyboard.IsVisible &&
            guide.Heading.Text.Contains("登録済み"), "single auto-pair, failed config retry stays offline");
        Click(guide.Dismiss);

        radio.Keys = [a with { Paired = true, CanPair = false }];
        radio.Pairings.Clear();
        Click(w.Bluetooth);
        Until(() => guide.Settings.IsVisible);
        Check(guide.Heading.Text.Contains("登録済み") && !guide.AddKeyboard.IsVisible && radio.Pairings.Count == 0,
            "never re-pair registered keyboard");
        radio.Devices = [TestBluetooth.Second];
        radio.Failure = false;
        Click(guide.Next);
        Check(guide.Candidates.Children.Count == 1 && !guide.Next.IsEnabled && !w.Lamp.IsVisible,
            "different settings target cannot silently replace previous");
        Select(0);
        Check(w.Lamp.IsVisible && radio.Connections.Last() == "cfg/2", "affirmed new settings target");
        Click(w.Bluetooth);

        radio.Keys = [a];
        radio.Failure = true;
        radio.Delayed = new();
        Start();
        Click(guide.Dismiss);
        radio.Delayed.SetResult([a]);
        Pump();
        Check(radio.Pairings.Count == 0 && !w.Shade.IsVisible && w.Bluetooth.IsEnabled, "late results after cancellation");
        radio.Delayed = null;
        radio.Result = DevicePairingResultStatus.PairingCanceled;
        Start();
        Check(!w.Shade.IsVisible && w.Bluetooth.IsEnabled && radio.Pairings.Count == 1,
            "Windows cancellation stops the flow");
        radio.Result = DevicePairingResultStatus.AccessDenied;
        Start();
        Check(guide.Settings.IsVisible && !w.Lamp.IsVisible && radio.Pairings.Count == 2, "access denied, no auto-retry");
        Click(guide.Dismiss);
        radio.Keys = [];
        Start();
        Check(guide.Heading.Text.Contains("見つかりません") && radio.Pairings.Count == 2, "no keyboard found");
        Click(guide.Dismiss);
        radio.Keys = [a with { CanPair = false }];
        Start();
        Check(guide.Settings.IsVisible && radio.Pairings.Count == 2, "ineligible device not paired");
        Click(guide.Dismiss);
        radio.Off = true;
        Click(w.Bluetooth);
        Check(guide.Settings.IsVisible && !guide.AddKeyboard.IsVisible && !w.SyncButton.IsEnabled, "Bluetooth unavailable");
        Click(guide.Dismiss);
        radio.Off = false;
        radio.Devices = [TestBluetooth.First, TestBluetooth.Second];
        Click(w.Bluetooth);
        Check(guide.Candidates.Children.Count == 2 && !guide.Next.IsEnabled, "multiple settings targets");
        Click(guide.Dismiss);
        Check(w.Current.Original.SameAs(original) && w.Current.Changed("X") && w.Bluetooth.IsEnabled,
            "draft kept after all failure paths");
        w.Current.Undo("X");
        radio.Devices = [];
        Click(w.Bluetooth);
        Check(guide.Heading.Text.Contains("見つかりません") && guide.AddKeyboard.IsVisible, "no 80EL");
        Click(guide.Dismiss);
        radio.Delayed = new();
        Start();
        radio.Delayed.SetException(new TimeoutException());
        Until(() => guide.Settings.IsVisible);
        Check(guide.Reason.Text.Contains("時間内") && radio.Pairings.Count == 2,
            "timeout with provisional result never pairs");
        Click(guide.Dismiss);
        radio.SettingsScan = new();
        Click(w.Bluetooth);
        w.BeginCapture(Micro.Buttons[0]);
        radio.SettingsScan.SetResult([]);
        Pump();
        Check(w.CapturePane.IsVisible && !guide.IsVisible, "discovery cannot interrupt key capture");
        LeftClick(w, undo: false);
        Until(() => guide.IsVisible);
        Check(!w.CapturePane.IsVisible, "show connection help after capture finishes");
        Click(guide.Dismiss);
        radio.SettingsScan = null;
        radio.Devices = [TestBluetooth.First];
        radio.Failure = false;
        Click(w.Bluetooth);
        Check(guide.Candidates.Children.Count == 1 && !guide.Next.IsEnabled, "manual reconnect keeps earlier ambiguity");
        Select(0);
        Check(w.Lamp.IsVisible && !guide.IsVisible && radio.Pairings.Count == 2, "chosen setting connects without pairing");
        Click(w.Bluetooth);
        Click(w.Bluetooth);
        Check(w.Lamp.IsVisible && !guide.IsVisible && radio.Pairings.Count == 2, "normal connection bypasses guide");
        Click(w.Bluetooth);
        w.Close();
    }
}
