using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;

namespace MicroManager;

public partial class MainWindow
{
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? automatic, keyboardSearch;
    Task? probe;
    string? settingsId;
    MicroCandidate? keyboard;
    MicroCandidate[]? keyboardChoices;
    bool paused, modeDismissed, autoPairBlocked, chooseSettings, wrongMode;
    DateTime nextPairAttempt;

    async Task MonitorAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await CheckConnectionAsync();
                await Task.Delay(TimeSpan.FromSeconds(session == null ? 2 : 4), lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { lifetime.Dispose(); }
    }

    void StopMonitoring()
    {
        paused = true;
        _ = lifetime.CancelAsync();
    }

    // 1 回の探索・接続または K モード確認が終了してから次の周期へ進む。
    internal async Task CheckConnectionAsync()
    {
        if (paused || busy || automatic != null) return;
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
                StartKeyboardSearch();
                return;
            }

            var devices = await FindSettingsAsync(ct);
            ct.ThrowIfCancellationRequested();
            var target = SettingsTarget(devices, settingsId);
            if (target != null)
            {
                settingsId = target.Id;
                await ReadDeviceAsync(target, ct);
            }
            else if (devices.Length > 0 || chooseSettings)
            {
                StopKeyboardSearch();
                chooseSettings = true;
                keyboardChoices = null;
                RefreshSelection();
                return;
            }

            StartKeyboardSearch();
        }
        catch (Exception e)
        {
            if (paused || busy) return;
            if (connected != null)
            {
                if (session != connected) return;
                Disconnect();
                ShowModeHint(e is WrongModeException);
            }
            else if (!ct.IsCancellationRequested)
            {
                if (e is WrongModeException)
                {
                    StopKeyboardSearch();
                    ShowModeHint(true);
                }
                else if (e is BluetoothUnavailableException or UnauthorizedAccessException)
                    StopKeyboardSearch();
                else StartKeyboardSearch();
            }
        }
        finally
        {
            automatic = null;
            probe = null;
        }
    }

    // 入力用の探索が最大 45 秒かかっても、FF10 の接続・モード確認は独立して続ける。
    void StartKeyboardSearch()
    {
        if (paused || busy || pane != null || chooseSettings || wrongMode ||
            keyboardChoices != null || keyboardSearch != null) return;
        keyboardSearch = new CancellationTokenSource();
        _ = TryKeyboardAsync(keyboardSearch);
    }

    void StopKeyboardSearch()
    {
        _ = keyboardSearch?.CancelAsync();
        keyboardSearch = null;
    }

    async Task TryKeyboardAsync(CancellationTokenSource search)
    {
        var ct = search.Token;
        var previous = keyboard;
        try
        {
            // 再接続は Windows に任せ、選択済みなら同じ入力機器の接続状態だけを反映する。
            var paired = await RunBluetoothAsync(bluetooth.FindPairedKeyboardsAsync, 9, ct);
            ct.ThrowIfCancellationRequested();
            if (previous != null)
            {
                keyboard = paired.FirstOrDefault(d => d.Id == previous.Id);
                return;
            }

            var found = paired.Where(d => d.Present).ToArray();
            if (found.Length == 0)
            {
                if (autoPairBlocked || DateTime.UtcNow < nextPairAttempt) return;
                found = await FindKeyboardsAsync(new Progress<int>(), ct);
                ct.ThrowIfCancellationRequested();
            }
            if (busy || pane != null || HeartHint.IsVisible) return;
            if (found.Length > 1 && found.Any(d => d.Present && (d.Paired || d.CanPair)))
            {
                keyboardChoices = found;
                return;
            }
            if (found is not [{ Present: true } target]) return;
            if (target.Paired || target.Connected)
            {
                keyboard = target;
                return;
            }
            if (!target.CanPair) return;

            nextPairAttempt = DateTime.UtcNow.AddSeconds(30);
            Notify("Windows に Micro のキーボード登録を依頼しています…");
            var status = await PairAsync(target, ct);
            ct.ThrowIfCancellationRequested();
            if (status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
            {
                autoPairBlocked = true;
                keyboard = target;
                Notify("キーボードの接続を確認しています…");
                return;
            }
            autoPairBlocked = status is DevicePairingResultStatus.PairingCanceled or DevicePairingResultStatus.AccessDenied
                or DevicePairingResultStatus.AuthenticationNotAllowed or DevicePairingResultStatus.RejectedByHandler;
            Notify(status == DevicePairingResultStatus.PairingCanceled ?
                "キーボードの登録をキャンセルしました。" : "キーボードを登録できませんでした。");
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested) return;
            if (e is UnauthorizedAccessException) autoPairBlocked = true;
            if (previous != null) keyboard = previous with { Connected = false };
            else if (DateTime.UtcNow < nextPairAttempt) Notify("キーボードを登録できませんでした。");
            System.Diagnostics.Debug.WriteLine(e);
        }
        finally
        {
            if (keyboardSearch == search)
            {
                keyboardSearch = null;
                if (keyboard?.Connected != previous?.Connected || keyboardChoices != null)
                {
                    if (!busy && keyboard?.Connected == true) Notify("キーボードが接続されました。");
                    if (!busy && previous?.Connected == true) Notify("キーボードの接続が切れました。");
                    RefreshSelection();
                }
            }
            search.Dispose();
        }
    }

    Task<MicroCandidate[]> FindSettingsAsync(CancellationToken ct) =>
        RunBluetoothAsync(bluetooth.FindSettingsAsync, 9, ct);

    Task<MicroCandidate[]> FindKeyboardsAsync(IProgress<int> progress, CancellationToken ct) =>
        RunBluetoothAsync(token => bluetooth.FindKeyboardsAsync(progress, token), 48, ct);

    Task<DevicePairingResultStatus> PairAsync(MicroCandidate target, CancellationToken ct) =>
        RunBluetoothAsync(token => bluetooth.PairAsync(target, token), 60, ct);

    // WinRT 側の終了が遅れても、呼び出し側は期限を過ぎた結果を待たない。
    static async Task<T> RunBluetoothAsync<T>(Func<CancellationToken, Task<T>> work, int seconds, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = limit.Token;
        return await Task.Run(() => work(token), token).WaitAsync(token);
    }
}
