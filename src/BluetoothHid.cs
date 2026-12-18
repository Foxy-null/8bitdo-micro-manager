using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MicroManager;

internal static class BluetoothHid
{
    static readonly Guid Hid = new("00001124-0000-1000-8000-00805f9b34fb");

    // BLUETOOTH_DEVICE_INFO の末尾の時刻と名前は参照しない。
    [StructLayout(LayoutKind.Sequential, Size = 560)]
    struct DeviceInfo
    {
        public uint Size;
        public ulong Address;
        public uint Class;
        public int Connected, Remembered, Authenticated;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    static extern nint BluetoothFindFirstRadio(ref uint size, out SafeFileHandle radio);
    [DllImport("bthprops.cpl", SetLastError = true)]
    static extern bool BluetoothFindNextRadio(nint find, out SafeFileHandle radio);
    [DllImport("bthprops.cpl")]
    static extern bool BluetoothFindRadioClose(nint find);
    [DllImport("bthprops.cpl")]
    static extern uint BluetoothGetDeviceInfo(SafeFileHandle radio, ref DeviceInfo device);
    [DllImport("bthprops.cpl")]
    static extern uint BluetoothEnumerateInstalledServices(SafeFileHandle radio, ref DeviceInfo device,
        ref uint count, [Out] Guid[] services);
    [DllImport("bthprops.cpl")]
    static extern uint BluetoothSetServiceState(SafeFileHandle radio, ref DeviceInfo device, in Guid service, uint flags);

    public static void Restart(ulong address, CancellationToken ct)
    {
        uint size = sizeof(uint);
        var find = BluetoothFindFirstRadio(ref size, out var radio);
        if (find == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var handle = radio;
        try
        {
            // 複数の無線アダプターがある場合に別の登録を操作しない。
            if (BluetoothFindNextRadio(find, out var other))
            {
                other.Dispose();
                throw new IOException("Bluetooth アダプターを特定できません。");
            }
            if (Marshal.GetLastPInvokeError() != 259) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally { BluetoothFindRadioClose(find); }

        var device = new DeviceInfo { Size = (uint)Marshal.SizeOf<DeviceInfo>(), Address = address };
        var services = new Guid[32];
        bool Installed()
        {
            uint count = (uint)services.Length;
            return BluetoothEnumerateInstalledServices(handle, ref device, ref count, services) == 0 &&
                Array.IndexOf(services, Hid, 0, (int)count) >= 0;
        }

        if (BluetoothGetDeviceInfo(handle, ref device) != 0 || device.Address != address ||
            device.Remembered == 0 || device.Authenticated == 0 || !Installed())
            throw new IOException("Micro のキーボードを確認できません。");
        if (device.Connected != 0) return;
        ct.ThrowIfCancellationRequested();
        uint error = BluetoothSetServiceState(handle, ref device, Hid, 0);
        if (error != 0) throw new Win32Exception((int)error);
        try { Thread.Sleep(550); }
        finally
        {
            // 無効化に成功した後はキャンセルされても必ず再有効化し、登録を確かめる。
            for (int i = 0; i < 3; i++)
            {
                BluetoothSetServiceState(handle, ref device, Hid, 1);
                Thread.Sleep(750);
                if (Installed()) break;
                if (i == 2) throw new IOException("Micro のキーボードを再び有効にできませんでした。");
            }
        }
    }
}
