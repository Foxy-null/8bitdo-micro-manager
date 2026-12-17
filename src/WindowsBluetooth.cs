using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;

namespace MicroManager;

// Id は同じ用途の候補内でだけ比較する。設定用と入力用の対応を推測しない。
internal sealed record MicroCandidate(string Id, string Address, int? Signal,
    bool Paired = false, bool CanPair = true, bool Present = true, BluetoothAddressType AddressType = default,
    bool Connected = false)
{
    public string Label(IReadOnlyList<MicroCandidate> devices)
    {
        if (Address.Length < 4) return "アドレス不明";
        string suffix = Address[^4..];
        return devices.Any(d => d.Id != Id && d.Address.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            ? Address : "末尾 " + suffix;
    }
}

internal interface IMicroBluetooth
{
    Task<MicroCandidate[]> FindSettingsAsync(CancellationToken ct);
    Task<IConnectedMicro> ConnectAsync(MicroCandidate target, CancellationToken ct);
    Task<MicroCandidate[]> FindPairedKeyboardsAsync(CancellationToken ct);
    Task<MicroCandidate[]> FindKeyboardsAsync(IProgress<int> count, CancellationToken ct);
    Task<DevicePairingResultStatus> PairAsync(MicroCandidate target, CancellationToken ct);
}

internal sealed class BluetoothUnavailableException(string detail) : IOException(detail);

internal sealed class WindowsBluetooth : IMicroBluetooth
{
    public async Task<MicroCandidate[]> FindSettingsAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, MicroCandidate>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        void Remember(ulong value, BluetoothAddressType type, int? signal)
        {
            string address = value.ToString("X12");
            string id = $"{address}/{type}";
            lock (found) found[id] = new(id, address, signal, AddressType: type);
        }
        void Received(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (args.Advertisement.LocalName != "80EL" || args.RawSignalStrengthInDBm == -127) return;
            Remember(args.BluetoothAddress, args.BluetoothAddressType, args.RawSignalStrengthInDBm);
        }
        watcher.Received += Received;
        try
        {
            watcher.Start();
            await Task.Delay(3500, ct);
            if (watcher.Status != BluetoothLEAdvertisementWatcherStatus.Started)
                throw new BluetoothUnavailableException($"Bluetooth の探索を開始できません（{watcher.Status}）。");
            lock (found) if (found.Count > 0) return found.Values.ToArray();
        }
        finally
        {
            watcher.Received -= Received;
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
        }

        // Windows に接続が残っている 80EL は広告が止まるため、再起動後も同じ設定先を探せるようにする。
        var selector = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
        var connected = await DeviceInformation.FindAllAsync(selector, Properties,
            DeviceInformationKind.AssociationEndpoint).AsTask(ct);
        foreach (var info in connected.Where(d => d.Name == "80EL"))
        {
            using var device = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(ct);
            if (device?.ConnectionStatus == BluetoothConnectionStatus.Connected)
                Remember(device.BluetoothAddress, device.BluetoothAddressType, null);
        }
        lock (found) return found.Values.ToArray();
    }

    public async Task<IConnectedMicro> ConnectAsync(MicroCandidate target, CancellationToken ct)
    {
        var result = new BleLink();
        try { await result.OpenAsync(target, ct); return result; }
        catch { result.Dispose(); throw; }
    }

    // Windows のキーボード登録は Bluetooth Classic と LE の両方を探索する。
    const string Selector =
        "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
        "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\")";
    const string Address = "System.Devices.Aep.DeviceAddress";
    const string Signal = "System.Devices.Aep.SignalStrength";
    const string Present = "System.Devices.Aep.IsPresent";
    const string Connected = "System.Devices.Aep.IsConnected";
    static readonly string[] Properties = [Address, Signal, Present, Connected];
    internal const string KeyboardName = "8BitDo Micro gamepad";

    static MicroCandidate? Keyboard(DeviceInformation info)
    {
        if (!string.Equals(info.Name?.Trim(), KeyboardName, StringComparison.OrdinalIgnoreCase)) return null;
        var properties = info.Properties;
        string address = properties.GetValueOrDefault(Address)?.ToString() ?? "";
        address = address.Replace(":", "").Replace("-", "").ToUpperInvariant();
        int? signal = properties.GetValueOrDefault(Signal) is int n && n is > -127 and < 0 ? n : null;
        bool paired = info.Pairing.IsPaired;
        bool connected = properties.GetValueOrDefault(Connected) is true;
        bool live = properties.GetValueOrDefault(Present) is true || connected;
        if (!paired && !live) return null;
        return new(info.Id, address, signal, paired, info.Pairing.CanPair, live, Connected: connected);
    }

    // 登録の確認だけなら、周囲の未登録機器の列挙完了を待つ必要はない。
    public async Task<MicroCandidate[]> FindPairedKeyboardsAsync(CancellationToken ct)
    {
        var selectors = new[] { BluetoothDevice.GetDeviceSelectorFromPairingState(true),
            BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) };
        var results = await Task.WhenAll(selectors.Select(selector =>
            DeviceInformation.FindAllAsync(selector, Properties, DeviceInformationKind.AssociationEndpoint).AsTask(ct)));
        return results.SelectMany(items => items).Select(Keyboard).OfType<MicroCandidate>().Where(d => d.Paired).ToArray();
    }

    // 近くに候補がなければ、Windows に残っている登録から設定画面へ案内できる。
    internal static MicroCandidate[] Available(IEnumerable<MicroCandidate> devices)
    {
        var live = devices.Where(d => d.Present).ToArray();
        return live.Length != 0 ? live : devices.Where(d => d.Paired).ToArray();
    }

    internal static DeviceWatcher CreateKeyboardWatcher() =>
        DeviceInformation.CreateWatcher(Selector, Properties, DeviceInformationKind.AssociationEndpoint);

    public async Task<MicroCandidate[]> FindKeyboardsAsync(IProgress<int> count, CancellationToken ct)
    {
        var watcher = CreateKeyboardWatcher();
        var completion = new TaskCompletionSource<MicroCandidate[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var devices = new Dictionary<string, DeviceInformation>();
        var matches = new Dictionary<string, MicroCandidate>();
        // 名前は Added より後の Updated で初めて届く場合がある。
        void Change(string id, DeviceInformation? added = null, DeviceInformationUpdate? update = null)
        {
            lock (devices)
            {
                if (completion.Task.IsCompleted || ct.IsCancellationRequested) return;
                try
                {
                    int before = matches.Values.Count(d => d.Present);
                    if (added != null) devices[id] = added;
                    else if (update == null) devices.Remove(id);
                    else if (devices.TryGetValue(id, out var known)) known.Update(update);
                    if (devices.TryGetValue(id, out var info) && Keyboard(info) is { } item)
                        matches[id] = item;
                    else matches.Remove(id);
                    int now = matches.Values.Count(d => d.Present);
                    if (now != before) count.Report(now);
                }
                catch (Exception e) { completion.TrySetException(e); }
            }
        }

        void Added(DeviceWatcher sender, DeviceInformation item) => Change(item.Id, added: item);
        void Updated(DeviceWatcher sender, DeviceInformationUpdate item) => Change(item.Id, update: item);
        void Removed(DeviceWatcher sender, DeviceInformationUpdate item) => Change(item.Id);
        void Done(DeviceWatcher sender, object args)
        {
            lock (devices) completion.TrySetResult(Available(matches.Values));
        }
        void Stopped(DeviceWatcher sender, object args) =>
            completion.TrySetException(new BluetoothUnavailableException("Windows の Bluetooth 探索が中断されました。"));

        watcher.Added += Added;
        watcher.Updated += Updated;
        watcher.Removed += Removed;
        watcher.EnumerationCompleted += Done;
        watcher.Stopped += Stopped;
        try
        {
            watcher.Start();
            // 時間切れを列挙完了として扱わない。途中の 1 台を自動登録するのを防ぐ。
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
        }
        finally
        {
            watcher.Added -= Added;
            watcher.Updated -= Updated;
            watcher.Removed -= Removed;
            watcher.EnumerationCompleted -= Done;
            watcher.Stopped -= Stopped;
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }
    }

    public async Task<DevicePairingResultStatus> PairAsync(MicroCandidate target, CancellationToken ct)
    {
        // 確定までの間に消えた機器や、すでに登録された機器を再登録しない。
        var info = await DeviceInformation.CreateFromIdAsync(target.Id, Properties,
            DeviceInformationKind.AssociationEndpoint).AsTask(ct);
        if (info == null || Keyboard(info) is not { } current || current.Id != target.Id ||
            (target.Address != "" && current.Address != target.Address))
            throw new IOException("選択した Micro を確認できません。もう一度探してください。");
        if (current.Paired) return DevicePairingResultStatus.AlreadyPaired;
        if (!current.CanPair) return DevicePairingResultStatus.NotReadyToPair;
        ct.ThrowIfCancellationRequested();
        if (!BluetoothDeviceId.FromId(current.Id).IsClassicDevice)
            return (await info.Pairing.PairAsync().AsTask(ct)).Status;

        // この Micro の Classic キーボード登録に限り、PIN 不要の確認に応答する。
        var pairing = info.Pairing.Custom;
        void Confirm(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
        {
            if (args.PairingKind == DevicePairingKinds.ConfirmOnly && args.DeviceInformation.Id == target.Id &&
                !ct.IsCancellationRequested) args.Accept();
        }
        pairing.PairingRequested += Confirm;
        try { return (await pairing.PairAsync(DevicePairingKinds.ConfirmOnly).AsTask(ct)).Status; }
        finally { pairing.PairingRequested -= Confirm; }
    }
}
