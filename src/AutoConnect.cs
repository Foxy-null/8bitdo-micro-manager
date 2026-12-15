using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Windows.Devices.Enumeration;

namespace MicroManager;

public partial class MainWindow
{
    const string CheckingKeyboard = "キーボードは登録済みです。設定を確認しています。";
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? automatic, keyboardSearch;
    Task? probe;
    string? settingsId;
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
        StopKeyboardSearch();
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
                SelectMicro.Content = "Micro を選ぶ";
                SelectMicro.Visibility = Visibility.Visible;
                return;
            }

            if (keyboardChoices == null) SelectMicro.Visibility = Visibility.Collapsed;
            if (target == null)
            {
                StartKeyboardSearch();
                return;
            }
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

    // Windows の機器列挙は最大 45 秒かかる。80EL の再探索をその間も続ける。
    void StartKeyboardSearch()
    {
        if (autoPairBlocked || chooseSettings || wrongMode || keyboardChoices != null || keyboardSearch != null ||
            DateTime.UtcNow < nextPairAttempt) return;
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
        try
        {
            var found = await FindKeyboardsAsync(new Progress<int>(), ct);
            ct.ThrowIfCancellationRequested();
            if (session != null || busy || pane != null || paused || HeartHint.IsVisible) return;
            if (found.Length > 1 && found.Any(CanAdd))
            {
                keyboardChoices = found;
                SelectMicro.Content = "キーボードを選ぶ";
                SelectMicro.Visibility = Visibility.Visible;
                return;
            }
            keyboardChoices = null;
            SelectMicro.Visibility = Visibility.Collapsed;
            if (found.Length != 1 || !CanAdd(found[0])) return;

            // OS の確認を取り消した後に同じダイアログを繰り返し開かない。
            nextPairAttempt = DateTime.UtcNow.AddSeconds(30);
            Notify("Windows に Micro のキーボード登録を依頼しています…");
            var status = await PairAsync(found[0], ct);
            ct.ThrowIfCancellationRequested();
            autoPairBlocked = status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired
                or DevicePairingResultStatus.PairingCanceled or DevicePairingResultStatus.AccessDenied
                or DevicePairingResultStatus.AuthenticationNotAllowed or DevicePairingResultStatus.RejectedByHandler;
            Notify(status switch
            {
                DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired => CheckingKeyboard,
                DevicePairingResultStatus.PairingCanceled => "キーボードの登録をキャンセルしました。",
                _ => "登録できませんでした。Bluetooth ボタンから再試行できます。"
            });
        }
        catch (Exception e)
        {
            if (e is UnauthorizedAccessException) autoPairBlocked = true;
            if (!ct.IsCancellationRequested && DateTime.UtcNow < nextPairAttempt)
                Notify("登録できませんでした。Bluetooth ボタンから再試行できます。");
            System.Diagnostics.Debug.WriteLine(e);
        }
        finally
        {
            if (keyboardSearch == search) keyboardSearch = null;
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
