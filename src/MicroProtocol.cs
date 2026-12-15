using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using static System.Buffers.Binary.BinaryPrimitives;

namespace MicroManager;

internal static class MicroProtocol
{
    public const int Size = 180, Page = 45;
    public const byte Write = 1, Read = 2, Commit = 6, Version = 0x0B, ConfigState = 0x11, Mode = 0x5A;
    public const byte Buttons = 0x03, Reports = 0x50;

    public static bool AllowsConfig(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && ReadUInt16LittleEndian(data) == 0x12;

    public static int? ButtonState(ReadOnlySpan<byte> packet)
    {
        // 入力通知と初回の状態照会の応答は、どちらも 16 バイトのヘッダーに 12 バイトの状態が続く。
        if (packet.Length < 28) return null;
        ushort kind = ReadUInt16LittleEndian(packet);
        if (kind != Buttons && !(kind is 0 or 4 && ReadUInt16LittleEndian(packet[2..]) == Buttons))
            return null;
        var state = packet[16..];
        int pressed = ReadInt32LittleEndian(state);
        if (state[8] != 0) pressed |= Micro.R2Mask;
        if (state[9] != 0) pressed |= Micro.L2Mask;
        return pressed;
    }

    public static ushort Crc(ReadOnlySpan<byte> payload)
    {
        ushort crc = 0xFFFF;
        foreach (byte value in payload)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0));
        }
        return crc;
    }

    // 要求は 17 バイトのヘッダー。通知は 16 バイトで各フィールドの位置が違う。
    public static byte[] Request(byte command, byte[] body, int offset = 0, ushort parameter = 0)
    {
        var bytes = new byte[17 + body.Length];
        bytes[0] = 4;
        bytes[1] = command;
        WriteUInt16LittleEndian(bytes.AsSpan(3), parameter);
        WriteUInt16LittleEndian(bytes.AsSpan(5), checked((ushort)body.Length));
        WriteUInt16LittleEndian(bytes.AsSpan(7), Crc(body));
        WriteInt32LittleEndian(bytes.AsSpan(9), command is Read or Write ? Size : body.Length);
        WriteInt32LittleEndian(bytes.AsSpan(13), offset);
        body.CopyTo(bytes, 17);
        return bytes;
    }

    public static byte[] Payload(byte[] response, byte command, int length, int offset = 0)
    {
        if (response.Length != 16 + length || response[0] != 4 || response[1] != 0 ||
            response[2] != command || response[3] != 0 ||
            ReadUInt16LittleEndian(response.AsSpan(4)) != length ||
            ReadUInt16LittleEndian(response.AsSpan(6)) != Crc(response.AsSpan(16)))
            throw new InvalidDataException($"Micro の応答が不正です（コマンド {command:X2}）。");
        if (command == Read && (ReadInt32LittleEndian(response.AsSpan(8)) != Size ||
                                ReadInt32LittleEndian(response.AsSpan(12)) != offset))
            throw new InvalidDataException("設定ページの長さまたは順番が一致しません。");
        return response[16..];
    }

    public static bool HasMappings(ReadOnlySpan<byte> data) =>
        data.Length == Size && ReadUInt32LittleEndian(data[8..]) == 0x20200911;

    public static byte[] Apply(byte[] original, Profile profile)
    {
        if (!HasMappings(original))
            throw new InvalidDataException("割り当ての有効フラグを確認できません。公式アプリで一度設定を保存し、再接続してください。");
        profile.Validate();
        byte[] data = (byte[])original.Clone();
        foreach (var b in Micro.Buttons)
        {
            var keys = profile.Bindings[b.Id];
            for (int i = 0; i < 4; i++)
                data[b.Offset + i] = i < keys.Length ? KeyboardMap.Usage(keys[i]) : (byte)0;
        }
        return data;
    }
}

internal sealed class WrongModeException() : IOException("Kモードに切り替えてください");

internal sealed class MicroSession(IConnectedMicro link)
{
    byte[]? baseline;
    public IConnectedMicro Link => link;
    public bool ReportsEnabled { get; private set; }

    // 書き込みと同じ変換を使う。名前や本体固有の領域は比較に影響しない。
    public bool Matches(Profile draft) => baseline is { } data && MicroProtocol.HasMappings(data) &&
        data.AsSpan().SequenceEqual(MicroProtocol.Apply(data, draft));

    async Task<byte[]> QueryAsync(byte command, int length, CancellationToken ct, int offset = 0)
    {
        var request = MicroProtocol.Request(command, new byte[length], offset);
        var reply = await link.QueryAsync(request, ct);
        return MicroProtocol.Payload(reply, command, length, offset);
    }

    public async Task CheckModeAsync(CancellationToken ct)
    {
        var mode = await QueryAsync(MicroProtocol.Mode, 1, ct);
        if (mode[0] != 2) throw new WrongModeException();
    }

    public async Task ConnectAsync(CancellationToken ct, Action<bool>? waiting = null)
    {
        baseline = null;
        await CheckModeAsync(ct);
        await QueryAsync(MicroProtocol.Version, 4, ct, offset: 0x01017040);
        await link.SendAsync(MicroProtocol.Request(MicroProtocol.ConfigState, [], parameter: 1), ct);
        if (!link.ConfigAllowed.IsCompleted)
        {
            waiting?.Invoke(true);
            // ❤ の許可通知を待つ。通知なしで読める機種では従来の読出し手順へ進む。
            try { await link.ConfigAllowed.WaitAsync(TimeSpan.FromSeconds(6), ct); }
            catch (TimeoutException) { }
            finally { waiting?.Invoke(false); }
        }
        ct.ThrowIfCancellationRequested();
        await link.SendAsync(MicroProtocol.Request(MicroProtocol.ConfigState, []), ct);
        baseline = await ReadAsync(ct);
        await SetReportsAsync(true, ct);
    }

    async Task SetReportsAsync(bool enabled, CancellationToken ct)
    {
        try
        {
            ushort mode = enabled ? (ushort)0x0501 : (ushort)0x0500;
            await link.SendAsync(MicroProtocol.Request(MicroProtocol.Reports, [], parameter: mode), ct);
            ReportsEnabled = enabled;
            if (enabled)
                await link.SendAsync(MicroProtocol.Request(MicroProtocol.Buttons, new byte[12]), ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is IOException or TimeoutException or System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            // 入力表示に対応しない場合も、検証済みの設定の読み出し・同期は有効。
            ReportsEnabled = false;
            System.Diagnostics.Debug.WriteLine(e);
        }
    }

    async Task<byte[]> ReadAsync(CancellationToken ct)
    {
        var data = new byte[MicroProtocol.Size];
        for (int offset = 0; offset < data.Length; offset += MicroProtocol.Page)
        {
            var page = await QueryAsync(MicroProtocol.Read, MicroProtocol.Page, ct, offset);
            page.CopyTo(data, offset);
        }
        return data;
    }

    public async Task<bool> SyncAsync(Profile saved, Action<byte[]> backup, CancellationToken ct)
    {
        var expected = baseline ?? throw new InvalidOperationException("Micro を再接続してください。");
        baseline = null; // 途中で失敗したら、次の書き込みには再接続と再読が必要。
        await CheckModeAsync(ct);
        byte[] fresh = await ReadAsync(ct);
        if (!fresh.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("接続後に本体の設定が変わりました。書き込みを中止しました。");

        var target = MicroProtocol.Apply(fresh, saved);
        if (target.AsSpan().SequenceEqual(fresh))
        {
            baseline = fresh;
            return false;
        }

        backup(fresh);
        if (ReportsEnabled) await SetReportsAsync(false, ct);
        for (int offset = 0; offset < target.Length; offset += MicroProtocol.Page)
        {
            var page = target[offset..(offset + MicroProtocol.Page)];
            await link.SendAsync(MicroProtocol.Request(MicroProtocol.Write, page, offset), ct);
        }
        await link.SendAsync(MicroProtocol.Request(MicroProtocol.Commit, [], parameter: 0x5B), ct);
        var result = await ReadAsync(ct);
        // 保存時に本体が先頭 2 バイトを更新する。各ページの CRC は ReadAsync で全バイトを検証済み。
        for (int i = 2; i < target.Length; i++)
            if (result[i] != target[i])
                throw new InvalidDataException($"書き込み後の設定が一致しません（位置 0x{i:X2}）。本体の設定を確認してください。");
        baseline = result;
        await SetReportsAsync(true, ct);
        return true;
    }
}
