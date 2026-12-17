using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Windows.Devices.Enumeration;

namespace MicroManager;

public partial class MainWindow
{
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? automatic, keyboardSearch;
    Task? probe;
    string? settingsId, retriedWithoutSettings;
    bool findingKeyboardAlone;
    MicroCandidate? keyboard;
    MicroCandidate[]? keyboardChoices;
    bool paused, modeDismissed, autoPairBlocked, chooseSettings, wrongMode, pairing;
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
        StopKeyboardSearch();
    }

    // 1 回の探索・接続または K モード確認が終了してから次の周期へ進む。
    internal async Task CheckConnectionAsync()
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
                if (session == connected) StartKeyboardSearch();
                return;
            }

            var devices = await FindSettingsAsync(ct);
            ct.ThrowIfCancellationRequested();
            var target = SettingsTarget(devices, settingsId);
            if (target == null && (devices.Length > 0 || chooseSettings))
            {
                StopKeyboardSearch();
                chooseSettings = true;
                keyboardChoices = null;
                RefreshBluetooth();
                return;
            }

            if (target == null)
            {
                StartKeyboardSearch();
                return;
            }
            settingsId = target.Id;
            await ReadDeviceAsync(target, ct);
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
                if (e is WrongModeException) ShowModeHint(true);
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

    // Windows の機器列挙は最大 45 秒かかる。80EL の再探索をその間も続ける。
    void StartKeyboardSearch()
    {
        if (paused || busy || chooseSettings || wrongMode || keyboardChoices != null || keyboardSearch != null) return;
        keyboardSearch = new CancellationTokenSource();
        _ = TryKeyboardAsync(keyboardSearch);
    }

    void StopKeyboardSearch()
    {
        _ = keyboardSearch?.CancelAsync();
        keyboardSearch = null;
        findingKeyboardAlone = false;
        pairing = false;
    }

    async Task CheckRegistrationAsync(CancellationToken ct)
    {
        MicroCandidate[] registered;
        try { registered = await RunBluetoothAsync(bluetooth.FindPairedKeyboardsAsync, 5, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // 登録一覧を取得できない環境でも通常の探索は続ける。
            System.Diagnostics.Debug.WriteLine(e);
            return;
        }
        ct.ThrowIfCancellationRequested();
        keyboard = registered.OrderByDescending(k => k.Connected).ThenByDescending(k => k.Present).FirstOrDefault();
        if (keyboard != null) retriedWithoutSettings = null;
        RefreshBluetooth();
    }

    void Registered(MicroCandidate target)
    {
        keyboard = target with { Paired = true, CanPair = false };
        autoPairBlocked = false;
        ModeHint.Visibility = Visibility.Collapsed;
        Notify("キーボードは登録済みです。");
    }

    async Task TryKeyboardAsync(CancellationTokenSource search)
    {
        var ct = search.Token;
        try
        {
            await CheckRegistrationAsync(ct);
            if (keyboard?.Present == true || autoPairBlocked || DateTime.UtcNow < nextPairAttempt) return;
            bool seen = false;
            var found = await FindKeyboardsAsync(new Progress<int>(count => seen |= count > 0), ct);
            ct.ThrowIfCancellationRequested();
            // 80EL への接続中に入力側が消える個体では、一度だけ設定通信を切って列挙し直す。
            if (seen && found.Length == 0 && session != null && keyboard == null && !busy &&
                retriedWithoutSettings != settingsId)
            {
                retriedWithoutSettings = settingsId;
                findingKeyboardAlone = true;
                Disconnect();
                found = await FindKeyboardsAsync(new Progress<int>(), ct);
                ct.ThrowIfCancellationRequested();
            }
            if (found.Length > 1 && found.Any(CanAdd))
            {
                keyboardChoices = found;
                return;
            }
            if (found.Length != 1 || !CanAdd(found[0])) return;

            // 本体の許可操作やキー編集中に Windows の確認画面を割り込ませない。
            while ((permissionDone?.Task ?? paneClosed?.Task) is { } pending)
                await pending.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (busy || paused || wrongMode) return;

            // OS の確認を取り消した後に同じダイアログを繰り返し開かない。
            nextPairAttempt = DateTime.UtcNow.AddSeconds(30);
            pairing = true;
            RefreshBluetooth();
            Notify("Windows に Micro のキーボード登録を依頼しています…");
            var status = await PairAsync(found[0], ct);
            ct.ThrowIfCancellationRequested();
            if (status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
            {
                Registered(found[0]);
                return;
            }
            autoPairBlocked = status is DevicePairingResultStatus.PairingCanceled or DevicePairingResultStatus.AccessDenied
                or DevicePairingResultStatus.AuthenticationNotAllowed or DevicePairingResultStatus.RejectedByHandler;
            Notify(status == DevicePairingResultStatus.PairingCanceled ?
                "キーボードの登録をキャンセルしました。" : "キーボードを登録できませんでした。");
        }
        catch (Exception e)
        {
            if (e is UnauthorizedAccessException) autoPairBlocked = true;
            if (!ct.IsCancellationRequested && pairing) Notify("キーボードを登録できませんでした。");
            System.Diagnostics.Debug.WriteLine(e);
        }
        finally
        {
            if (keyboardSearch == search)
            {
                keyboardSearch = null;
                findingKeyboardAlone = false;
                pairing = false;
                RefreshBluetooth();
            }
            search.Dispose();
        }

        static bool CanAdd(MicroCandidate item) => item.Present && !item.Paired && item.CanPair;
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
