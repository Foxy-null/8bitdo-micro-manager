using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using static System.Buffers.Binary.BinaryPrimitives;
using static MicroManager.MicroProtocol;

namespace MicroManager.Tests;

static partial class Program
{
    static int count;
    static void Check(bool ok, string test)
    {
        if (!ok) throw new Exception("FAILED: " + test);
        Console.WriteLine($"ok {++count} - {test}");
    }

    static void Reject<T>(Action action, string test) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, test); return; }
        throw new Exception("Expected " + typeof(T).Name + " for " + test);
    }

    [STAThread]
    static int Main()
    {
        string temp = Directory.CreateTempSubdirectory("MicroManagerTests-").FullName;
        try
        {
            Keyboard();
            Storage(Path.Combine(temp, "storage"));
            ButtonReports();
            Protocol();
            ServiceLookup();
            WindowTests(Path.Combine(temp, "ui"));
            Console.WriteLine($"Passed {count} checks");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(temp, true); }
    }

    static void Keyboard()
    {
        var chord = new Chord();
        void Down(Key k) => chord.Press(k, KeyboardMap.Code(k));
        Down(Key.LeftCtrl); Down(Key.A); Down(Key.A); Down(Key.B);
        Check(chord.Release(Key.A) == null && chord.Release(Key.LeftCtrl) == null &&
              chord.Release(Key.B)!.SequenceEqual(["ControlLeft", "KeyA", "KeyB"]), "order, repeat, last release");
        Down(Key.A); Down(Key.B); Down(Key.C); Down(Key.D);
        chord.Release(Key.D); chord.Release(Key.C); chord.Release(Key.B);
        Check(chord.Release(Key.A)!.Length == 4, "four normal keys");
        Down(Key.A); Down(Key.B); Down(Key.C); Down(Key.D); Down(Key.E);
        foreach (Key k in new[] { Key.A, Key.B, Key.C, Key.D }) chord.Release(k);
        Check(chord.Error != null && chord.Release(Key.E) == null, "reject five as a group");
        Down(Key.ImeProcessed);
        Check(chord.Error != null && chord.Release(Key.ImeProcessed) == null, "ignore IME");
        chord.ToggleWindowsKey(Key.LWin);
        chord.ToggleWindowsKey(Key.LWin);
        Check(chord.Keys.Length == 0, "deselect Win");
        chord.ToggleWindowsKey(Key.LWin);
        Down(Key.LeftShift); Down(Key.A); Down(Key.B); Down(Key.C);
        chord.Release(Key.A); chord.Release(Key.B); chord.Release(Key.C);
        Check(chord.Error != null && chord.Release(Key.LeftShift) == null && chord.Keys.Length == 0,
            "on-screen Win counts toward the four key limit");
        Check(KeyboardMap.Code(Key.Enter, 0x11c) == "NumpadEnter" && KeyboardMap.Code(Key.OemPipe, 0x7d) == "IntlYen" &&
            KeyboardMap.Usage("ControlRight") == 0xe4 && KeyboardMap.Usage("KeyB") == 5, "physical keys");
    }

    static void Storage(string root)
    {
        var store = new ProfileStore(root);
        var a = Slot.Create(Profile.New("標準"));
        var b = Slot.Create(Profile.New("お絵描き"));
        Check(store.Load([]).Count == 0 && a.Dirty, "empty folder");
        store.Save(a);
        Reject<IOException>(() => store.Save(Slot.Create(Profile.New("標準"))), "stale new draft cannot create a second standard");
        b.Draft.Bindings["A"] = ["KeyA", "KeyB"];
        b.Draft.Bindings["Y"] = ["MetaLeft", "KeyE"];
        b.Draft.Bindings["B"] = ["MetaRight"];
        store.Save(b);
        b.Draft.Bindings["A"] = ["KeyB", "KeyA"];
        b.Draft.Bindings["X"] = [];
        b.Undo("A");
        Check(!b.Changed("A") && b.Changed("X") && b.Dirty, "undo one binding");
        b.Undo("X");
        Check(!b.Dirty, "undo last change");
        b.Reset();
        Check(b.Dirty && b.Original.Bindings["A"].Length == 2, "reset draft only");
        store.SaveSettings(new Preferences { Theme = "dark", Color = "#000000", Selected = b.FileName, Order = [b.FileName, a.FileName] });
        var p = store.LoadSettings();
        var all = store.Load(p.Order);
        Check(all[0].Original.SameAs(b.Original) && p.Selected == b.FileName && p.Theme == "dark" && p.Color == "#000000",
            "settings persist without changing profiles");
        var export = Path.Combine(root, "shared.json");
        ProfileStore.SaveProfile(export, b.Original, false);
        string json = File.ReadAllText(export);
        Check(ProfileStore.Read(export).SameAs(b.Original) && !json.Contains("dark"), "UTF-8 exchange");
        foreach (var invalid in new[]
        {
            json.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"),
            json.Replace("\"version\": 1", "\"version\": 2"), json.Replace("\"Left\"", "\"Other\""),
            json.Replace("\"KeyB\"", "\"KeyA\""), json.Replace("\"KeyB\"", "\"Unknown\""),
            json.Replace("\"KeyB\"", "\"KeyB\", \"KeyC\", \"KeyD\", \"KeyE\""),
            "{", new string(' ', 65537)
        })
        {
            File.WriteAllText(export, invalid);
            Reject<InvalidDataException>(() => ProfileStore.Read(export), "invalid file");
        }
        var newFile = Path.Combine(store.Folder, "external.json");
        File.WriteAllText(newFile, json);
        Reject<InvalidDataException>(() => store.Load(p.Order), "folder duplicate names");
        File.WriteAllText(newFile, "{");
        Reject<InvalidDataException>(() => store.Load(p.Order), "folder incomplete");
        ProfileStore.SaveProfile(newFile, Profile.New("外部"), true);
        File.Delete(Path.Combine(store.Folder, b.FileName));
        Check(store.Load(p.Order).Select(x => x.Original.Name).SequenceEqual(["標準", "外部"]), "external add and remove");
        ProfileStore.SaveProfile(Path.Combine(store.Folder, a.FileName), Profile.New("外部更新"), true);
        Reject<IOException>(() => store.Save(a), "prevent overwriting external changes");
        Reject<IOException>(() => store.Rename(a, "新しい名前"), "rename checks external changes");
        Reject<IOException>(() => store.Delete(a), "delete checks external changes");
        Check(a.Draft.Name == "標準" && ProfileStore.Read(Path.Combine(store.Folder, a.FileName)).Name == "外部更新",
            "stale profile remains unchanged");
        var pending = Slot.Create(Profile.New("未保存"));
        store.Rename(pending, "編集中");
        store.Delete(pending);
        Check(pending.IsNew && pending.Dirty && !File.Exists(Path.Combine(store.Folder, pending.FileName)),
            "rename and remove a new draft without touching disk");
        Check(File.ReadAllBytes(store.Backup(new byte[Size])).Length == Size, "backup raw bytes");
    }

    static void ButtonReports()
    {
        Check(Convert.ToHexString(Request(Reports, [], parameter: 0x0501)) == "04500001050000FFFF0000000000000000",
            "Micro report enable packet");
        int[] masks = [0x4000, 0x400, 8, 0x200, 0x80, 0x40, 0x100, 0x10000,
                       0x8000, 0x800, 1, 0x10, 0x2000, 0x20, 0x1000, 0x20000];
        Check(Micro.Buttons.Select(b => b.Mask).SequenceEqual(masks), "16 physical button masks in display order");
        using var link = new BleLink();
        int changes = 0;
        link.ButtonsChanged += () => changes++;
        link.Receive([0x12, 0]);
        byte[] packet = new byte[28];
        packet[0] = 4;
        packet[2] = 3;
        packet[4] = 12;
        WriteInt32LittleEndian(packet.AsSpan(16), 0x2200);
        WriteUInt16LittleEndian(packet.AsSpan(6), Crc(packet.AsSpan(16)));
        link.Receive(packet);
        link.Receive(packet);
        Check(link.ConfigAllowed.IsCompletedSuccessfully && changes == 1 && link.PressedButtons == 0x2200,
            "initial held buttons after approval, ignore duplicate state");
        packet[2] = Mode;
        link.Receive(packet);
        packet[0] = 3;
        packet[2] = 0;
        packet[24] = 1;
        link.Receive(packet[..27]);
        Check(changes == 1 && link.PressedButtons == 0x2200, "ignore unrelated and incomplete notifications");
        link.Receive(packet);
        Check(link.PressedButtons == 0xA200, "live R2 plus digital input");
        packet[24] = 0;
        packet[25] = 255;
        link.Receive(packet);
        Check(link.PressedButtons == 0x6200, "live L2 plus digital input");
        packet.AsSpan(16).Clear();
        link.Receive(packet);
        Check(link.PressedButtons == 0 && changes == 4, "release all buttons");
    }

    static void Protocol()
    {
        Check(MicroProtocol.AllowsConfig([0x12,0,0,0]) && !MicroProtocol.AllowsConfig([4,0,0x12,0]) &&
            !MicroProtocol.AllowsConfig([0x12]) && !MicroProtocol.AllowsConfig([0x12,1]), "Android allowConfigDone header");
        Check(Crc(new byte[45]) == 0xcf30 && Crc([]) == 0xffff, "CRC vectors");
        Check(Convert.ToHexString(Request(Mode,[0])) == "045A0000000100BF40010000000000000000", "mode query");
        Check(Convert.ToHexString(Request(MicroProtocol.Version, new byte[4], 0x01017040)) == "040B00000004000024040000004070010100000000", "version query");
        Check(Convert.ToHexString(Request(Commit,[],parameter:0x5b)) == "0406005B000000FFFF0000000000000000", "commit vector");
        var profile = Profile.New("Test");
        byte[] seed = Enumerable.Range(0, Size).Select(i => (byte)i).ToArray();
        WriteInt32LittleEndian(seed.AsSpan(4), 0x20200911);
        WriteInt32LittleEndian(seed.AsSpan(8), 0x20200911);
        var baseline = Apply(seed, profile);
        var win = Profile.New("Windows");
        win.Bindings["A"] = ["MetaLeft", "KeyE"];
        win.Bindings["B"] = ["MetaRight"];
        Check(Convert.ToHexString(Apply(seed, win), 12, 8) == "E3080000E7000000", "left and right GUI HID usages");
        var silent = new Device(baseline) { ConfigAllowed = new TaskCompletionSource().Task };
        new MicroSession(silent).ConnectAsync(default).GetAwaiter().GetResult();
        Check(silent.States.SequenceEqual([1, 0]) && silent.Pages == 4 && silent.Writes == 0 && silent.Commits == 0,
            "read-only fallback when the permission notification does not arrive");
        using var stop = new CancellationTokenSource();
        var pending = new Device(baseline) { ConfigAllowed = new TaskCompletionSource().Task };
        var waiting = new MicroSession(pending).ConnectAsync(stop.Token);
        stop.Cancel();
        Reject<OperationCanceledException>(() => waiting.GetAwaiter().GetResult(), "cancel during approval wait");
        Check(pending.Pages == 0 && pending.States.SequenceEqual([1]), "cancelled approval never reads or writes");
        Check(Enumerable.Range(0, Size).All(i => i is >= 12 and < 44 or >= 52 and < 84 || baseline[i] == seed[i]),
            "preserve 116 bytes including sleep");
        var fake = new Device(baseline);
        var session = new MicroSession(fake);
        void Connect() => session.ConnectAsync(default).GetAwaiter().GetResult();
        bool Sync(Action<byte[]>? backup = null) =>
            session.SyncAsync(profile, backup ?? (_ => { }), default).GetAwaiter().GetResult();
        Check(!session.Matches(profile), "no comparison until the device has been read");
        Connect();
        Check(session.Matches(profile with { Name = "別名" }), "ignore profile name when comparing with the device");
        foreach (var b in Micro.Buttons)
        {
            var edited = profile.Copy();
            edited.Bindings[b.Id] = ["KeyA", "KeyB", "KeyC", "KeyD"];
            Check(!session.Matches(edited), "comparison covers " + b.Id);
        }
        Check(!Sync() && fake.Writes == 0, "no-op");
        Check(session.ReportsEnabled && fake.ReportModes.SequenceEqual([0x0501]) && fake.Snapshots == 1,
            "start button reports once on connect, no restart for no-op");
        profile.Bindings["A"] = ["ControlLeft", "KeyA", "KeyB"];
        byte[] expected = (byte[])baseline.Clone();
        new byte[] { 0xe0, 4, 5, 0 }.CopyTo(expected, 12);
        bool backedUp = false;
        Check(Sync(data => backedUp = data.SequenceEqual(baseline) && fake.Writes == 0) && backedUp &&
            fake.Data.SequenceEqual(expected) && fake.Writes == 4 && fake.Commits == 1, "backup, four writes, commit, verify one change");
        var reordered = profile.Copy();
        Array.Reverse(reordered.Bindings["A"]);
        Check(session.Matches(profile) && !session.Matches(reordered), "compare exact shortcut order against verified readback");
        Check(fake.ReportModes.SequenceEqual([0x0501, 0x0500, 0x0501]) && fake.Snapshots == 2,
            "pause input reports during sync and resume after verification");
        var unsupported = new Device(baseline) { RejectReports = true };
        var older = new MicroSession(unsupported);
        older.ConnectAsync(default).GetAwaiter().GetResult();
        Check(!older.ReportsEnabled && older.SyncAsync(profile, _ => { }, default).GetAwaiter().GetResult()
            && unsupported.Data.SequenceEqual(expected), "optional report failure preserves verified sync");
        fake.Data[3] ^= 1;
        Reject<InvalidDataException>(() => Sync(), "changed baseline");
        Reject<InvalidOperationException>(() => Sync(), "must reconnect after error");
        profile.Bindings["A"] = [];
        Connect();
        Reject<IOException>(() => Sync(_ => throw new IOException()), "failed backup");
        Check(fake.Writes == 4, "no writes on backup failure or mismatch");
        fake.Data[8] = 0;
        Connect();
        Check(!session.Matches(profile), "invalid mapping flag cannot claim that settings match");
        Reject<InvalidDataException>(() => Sync(), "unknown flag");
        fake.Data[8] = 0x11;
        fake.ModeValue = 1;
        Reject<WrongModeException>(Connect, "wrong mode");
        fake.ModeValue = 2;
        foreach (int index in new[] { 0, 2, 3, 4, 6, 8, 12, 16 })
        {
            fake.Corrupt = index;
            Reject<InvalidDataException>(Connect, "corrupted reply at " + index);
        }
        fake.Corrupt = -1;
        fake.Missing = true;
        Reject<TimeoutException>(Connect, "missing page");
        fake.Missing = false;
        Connect();
        fake.FailWrite = 2;
        Reject<IOException>(() => Sync(), "write failed midway");
        Check(fake.Commits == 1, "no partial commit");
        fake.FailWrite = -1;
        foreach (int offset in new[] { 2, 3, 8, 12, 0x3C, Size - 1 })
        {
            fake.Data = (byte[])expected.Clone();
            fake.AfterCommit = data => data[offset] ^= 1;
            Connect();
            Reject<InvalidDataException>(() => Sync(), $"verify mismatch at {offset:X2}");
        }

        fake.Data = (byte[])baseline.Clone();
        fake.AfterCommit = _ => fake.Corrupt = 16;
        Connect();
        Reject<InvalidDataException>(() => Sync(), "first byte still protected by readback page CRC");
        fake.Corrupt = -1;

        profile = Profile.New("Test");
        profile.Bindings["Star"] = ["KeyA"];
        fake.Data = (byte[])baseline.Clone();
        fake.AfterCommit = data => { data[0] ^= 2; data[1] ^= 0xAC; };
        Connect();
        var before = (byte[])fake.Data.Clone();
        int commits = fake.Commits;
        Check(Sync() && fake.Data[0x3C] == 4 && fake.Data[0] != before[0] && fake.Data[1] != before[1],
            "device-updated first two bytes accepted after a star assignment");
        Check(session.Matches(profile), "updated device metadata does not turn sync back on");
        Check(!Sync() && fake.Commits == commits + 1, "keep complete readback as baseline, no repeat commit");
        fake.Data[0] ^= 1;
        Reject<InvalidDataException>(() => Sync(), "pre-write comparison still checks all 180 bytes");
    }

    sealed class Device(byte[] data) : IConnectedMicro
    {
        public event Action? Disconnected;
        public event Action? ButtonsChanged;
        public int PressedButtons { get; private set; }
        public void Press(int buttons) { PressedButtons = buttons; ButtonsChanged?.Invoke(); }
        public Task ConfigAllowed { get; set; } = Task.CompletedTask;
        public bool Connected { get; private set; } = true;
        public ManualResetEventSlim? DelayDisposal;
        public int DisposalThread;
        public void Drop() { Connected = false; Disconnected?.Invoke(); }
        public void Dispose()
        {
            DisposalThread = Environment.CurrentManagedThreadId;
            DelayDisposal?.Wait(TimeSpan.FromSeconds(3));
            Drop();
        }
        public TaskCompletionSource<byte[]>? DelayedMode;
        public int ModeQueries, Pages;
        public readonly List<int> States = [];
        public readonly List<int> ReportModes = [];
        public int Snapshots;
        public bool RejectReports;
        public byte[] Data = (byte[])data.Clone();
        public byte ModeValue = 2;
        public int Corrupt = -1, FailWrite = -1, Writes, Commits;
        public bool Missing;
        public Action<byte[]>? AfterCommit;
        readonly byte[] staging = new byte[Size];

        public Task<byte[]> QueryAsync(byte[] packet, CancellationToken ct)
        {
            int offset = ReadInt32LittleEndian(packet.AsSpan(13));
            var cmd = packet[1];
            if (cmd == Mode)
            {
                ModeQueries++;
                if (DelayedMode != null) return DelayedMode.Task;
            }
            if (cmd == Read) Pages++;
            if (Missing && cmd == Read && offset == 90) throw new TimeoutException();
            byte[] body = cmd switch
            {
                Read => Data[offset..(offset + Page)],
                MicroProtocol.Version => [1, 0, 0, 0],
                Mode => [ModeValue], _ => throw new Exception("unexpected query")
            };
            byte[] result = new byte[16 + body.Length];
            result[0] = 4; result[2] = cmd; result[4] = (byte)body.Length;
            result[8] = cmd == Read ? (byte)Size : (byte)body.Length;
            WriteInt32LittleEndian(result.AsSpan(12), offset);
            WriteUInt16LittleEndian(result.AsSpan(6), Crc(body));
            body.CopyTo(result, 16);
            if (cmd == Read && Corrupt >= 0) result[Corrupt] ^= 1;
            return Task.FromResult(result);
        }

        public Task SendAsync(byte[] packet, CancellationToken ct)
        {
            if (packet[1] == Write)
            {
                int offset = ReadInt32LittleEndian(packet.AsSpan(13));
                if (offset == Page * FailWrite) throw new IOException();
                if (packet.Length != 62 || Crc(packet.AsSpan(17)) != ReadUInt16LittleEndian(packet.AsSpan(7)))
                    throw new Exception("bad write");
                packet[17..].CopyTo(staging, offset);
                Writes++;
            }
            else if (packet[1] == Commit)
            {
                Data = (byte[])staging.Clone();
                AfterCommit?.Invoke(Data);
                Commits++;
            }
            else if (packet[1] == ConfigState) States.Add(packet[3]);
            else if (packet[1] == Reports)
            {
                if (RejectReports) throw new NotSupportedException();
                ReportModes.Add(ReadUInt16LittleEndian(packet.AsSpan(3)));
                if (ReportModes[^1] == 0x0500) Press(0);
            }
            else if (packet[1] == Buttons) Snapshots++;
            else throw new Exception("unexpected command");
            return Task.CompletedTask;
        }
    }
}
