using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace MicroManager;

internal interface IConnectedMicro : IDisposable
{
    Task ConfigAllowed { get; }
    Task SendAsync(byte[] packet, CancellationToken ct);
    Task<byte[]> QueryAsync(byte[] packet, CancellationToken ct);
    event Action? Disconnected;
    event Action? ButtonsChanged;
    int PressedButtons { get; }
    bool Connected { get; }
}

internal sealed class BleLink : IConnectedMicro
{
    static readonly Guid ServiceId = new("0000ff10-0000-1000-8000-00805f9b34fb");
    static readonly Guid ConfigId = new("0000ff13-0000-1000-8000-00805f9b34fb");
    BluetoothLEDevice? device;
    GattDeviceService? service;
    GattCharacteristic? config;
    readonly TaskCompletionSource allowed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task ConfigAllowed => allowed.Task;
    public event Action? Disconnected;
    public event Action? ButtonsChanged;
    event Action<byte[]>? Response;
    int pressedButtons;
    public int PressedButtons => Volatile.Read(ref pressedButtons);
    public bool Connected => device?.ConnectionStatus == BluetoothConnectionStatus.Connected;

    // UUID 指定が正常終了して 0 件のときだけ、同じ機器の全サービスを 1 回調べる。
    internal static async Task<T> FindServiceAsync<T>(Func<bool, Task<IReadOnlyList<T>>> query,
        Func<T, bool> isMicroService) where T : class, IDisposable
    {
        var direct = await query(false);
        var services = (direct.Count == 0 ? await query(true) : direct).ToArray();
        T? selected = null;
        try
        {
            var matches = services.Where(isMicroService).ToArray();
            if (matches.Length == 0) throw new IOException("設定サービス FF10 が見つかりません。");
            if (matches.Length > 1) throw new IOException("設定サービス FF10 が複数あります。接続先を特定できません。");
            selected = matches[0];
            return selected;
        }
        finally
        {
            foreach (var item in services)
                if (!ReferenceEquals(item, selected)) item.Dispose();
        }
    }

    public async Task OpenAsync(MicroCandidate target, CancellationToken ct)
    {
        device = await BluetoothLEDevice.FromBluetoothAddressAsync(Convert.ToUInt64(target.Address, 16), target.AddressType).AsTask(ct)
            ?? throw new IOException("Micro に接続できません。Bluetooth の設定をご確認ください。");
        async Task<IReadOnlyList<GattDeviceService>> Query(bool all)
        {
            ct.ThrowIfCancellationRequested();
            var result = all
                ? await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct)
                : await device.GetGattServicesForUuidAsync(ServiceId, BluetoothCacheMode.Uncached).AsTask(ct);
            Check(result.Status);
            return result.Services;
        }
        service = await FindServiceAsync(Query, item => item.Uuid == ServiceId);
        var items = await service.GetCharacteristicsForUuidAsync(ConfigId, BluetoothCacheMode.Uncached).AsTask(ct);
        Check(items.Status);
        const GattCharacteristicProperties required = GattCharacteristicProperties.Notify | GattCharacteristicProperties.Write;
        if (items.Characteristics.Count != 1 || (items.Characteristics[0].CharacteristicProperties & required) != required)
            throw new IOException("Micro の設定用通信 FF13 を利用できません。");
        config = items.Characteristics[0];
        config.ValueChanged += ConfigNotification;
        var status = await config.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);
        Check(status);
        device.ConnectionStatusChanged += StatusChanged;
        if (!Connected) throw new IOException("Micro への接続が切れました。");
    }

    void StatusChanged(BluetoothLEDevice sender, object args)
    {
        try
        {
            if (sender.ConnectionStatus != BluetoothConnectionStatus.Disconnected) return;
            allowed.TrySetCanceled();
            Disconnected?.Invoke();
        }
        catch (ObjectDisposedException) { } // 切断と解放が同時に届いた場合。
    }

    // 設定許可と物理ボタンの通知は、通常の要求への応答を待つ間にも到着する。
    void ConfigNotification(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        using var reader = DataReader.FromBuffer(args.CharacteristicValue);
        var packet = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(packet);
        Receive(packet);
    }

    internal void Receive(byte[] packet)
    {
        if (MicroProtocol.AllowsConfig(packet)) allowed.TrySetResult();
        else if (MicroProtocol.ButtonState(packet) is int buttons)
        {
            if (Interlocked.Exchange(ref pressedButtons, buttons) != buttons) ButtonsChanged?.Invoke();
        }
        else Response?.Invoke(packet);
    }

    static void Check(GattCommunicationStatus status)
    {
        if (status != GattCommunicationStatus.Success)
            throw new IOException($"Bluetooth 通信に失敗しました（{status}）。");
    }

    public async Task SendAsync(byte[] packet, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (config == null || !Connected) throw new IOException("Micro への接続が切れました。");
        using var writer = new DataWriter();
        writer.WriteBytes(packet);
        var status = await config.WriteValueAsync(writer.DetachBuffer(), GattWriteOption.WriteWithResponse).AsTask(ct);
        Check(status);
        await Task.Delay(180, ct);
    }

    public async Task<byte[]> QueryAsync(byte[] packet, CancellationToken ct)
    {
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Received(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 4 && bytes[1] == 0 && bytes[2] == packet[1])
                reply.TrySetResult(bytes);
        }
        Response += Received;
        try
        {
            await SendAsync(packet, ct);
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
        }
        finally { Response -= Received; }
    }

    public void Dispose()
    {
        if (device != null) device.ConnectionStatusChanged -= StatusChanged;
        if (config != null) config.ValueChanged -= ConfigNotification;
        allowed.TrySetCanceled();
        config = null;
        service?.Dispose();
        device?.Dispose();
        device = null;
        service = null;
    }
}
