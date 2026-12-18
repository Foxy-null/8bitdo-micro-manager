using System;
using System.Threading;
using System.Threading.Tasks;

namespace MicroManager;

public partial class MainWindow
{
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? automatic;
    Task? probe;
    string? settingsId;
    bool paused, modeDismissed, chooseSettings, wrongMode, findingKeyboardAlone;

    async Task MonitorAsync()
    {
        // 本体の読み出し許可を待つ間も、Windows 側の再接続を表示する。
        try { await Task.WhenAll(Watch(CheckSettingsAsync), Watch(CheckKeyboardAsync)); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { lifetime.Dispose(); }

        async Task Watch(Func<Task> check)
        {
            while (!lifetime.IsCancellationRequested)
            {
                await check();
                int seconds = keyboardSearch != null ? 1 : session == null ? 2 : 4;
                await Task.Delay(TimeSpan.FromSeconds(seconds), lifetime.Token);
            }
        }
    }

    void StopMonitoring()
    {
        paused = true;
        _ = lifetime.CancelAsync();
        StopKeyboardSearch();
    }

    // 1 回の探索・接続または K モード確認が終了してから次の周期へ進む。
    internal async Task CheckSettingsAsync()
    {
        if (paused || busy || automatic != null || findingKeyboardAlone) return;
        using var attempt = new CancellationTokenSource();
        automatic = attempt;
        var ct = attempt.Token;
        var connected = session;
        try
        {
            if (connected != null)
            {
                attempt.CancelAfter(TimeSpan.FromSeconds(7));
                probe = Task.Run(() => connected.CheckModeAsync(ct), ct).WaitAsync(ct);
                await probe;
                return;
            }

            var devices = await FindSettingsAsync(ct);
            ct.ThrowIfCancellationRequested();
            var target = SettingsTarget(devices, settingsId);
            if (target == null && (devices.Length > 0 || chooseSettings))
            {
                chooseSettings = true;
                RefreshBluetooth();
                return;
            }

            if (target == null) return;
            settingsId = target.Id;
            await ReadDeviceAsync(target, ct);
        }
        catch (Exception e)
        {
            if (paused || busy) return;
            if (connected != null)
            {
                if (session != connected) return;
                Disconnect();
            }
            if (e is WrongModeException) ShowModeHint();
        }
        finally
        {
            automatic = null;
            probe = null;
        }
    }

    Task<MicroCandidate[]> FindSettingsAsync(CancellationToken ct) =>
        RunBluetoothAsync(bluetooth.FindSettingsAsync, 9, ct);

    // WinRT 側の終了が遅れても、呼び出し側は期限を過ぎた結果を待たない。
    static async Task<T> RunBluetoothAsync<T>(Func<CancellationToken, Task<T>> work, int seconds, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = limit.Token;
        return await Task.Run(() => work(token), token).WaitAsync(token);
    }
}
