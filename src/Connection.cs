using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace MicroManager;

public partial class MainWindow
{
    readonly IMicroBluetooth bluetooth;
    MicroSession? session;
    TaskCompletionSource? permissionDone;
    CancellationTokenSource? operation;
    bool busy => operation != null;
    bool syncing;

    void RefreshConnection()
    {
        bool online = session != null;
        Board.IsEnabled = ProfilesButton.IsEnabled = ResetButton.IsEnabled = !syncing;
        Photo.Opacity = online ? 1 : .5;
        ShowPressedButtons(!syncing && session is { ReportsEnabled: true } ? session.Link.PressedButtons : 0);
        RefreshActions();
        RefreshBluetooth();
    }

    void RefreshBluetooth()
    {
        bool online = session != null;
        Bluetooth.IsEnabled = !busy && keyboardSearch == null;
        Bluetooth.Content = online ? "本体の自動接続を一時停止" : paused ? "本体の自動接続を再開" : "本体を探す";
        SelectMicro.Visibility = chooseSettings && !paused ? Visibility.Visible : Visibility.Collapsed;
        SelectMicro.IsEnabled = !busy && keyboardSearch == null;
        RefreshInput();
    }

    void Disconnect()
    {
        _ = operation?.CancelAsync();
        ReleaseSettings();
    }

    void ReleaseSettings()
    {
        _ = automatic?.CancelAsync();
        var old = session?.Link;
        session = null;
        if (old != null) _ = Task.Run(() => Release(old));
        RefreshConnection();
    }

    static void Release(IConnectedMicro device)
    {
        try { device.Dispose(); }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine(e); }
    }

    void LostDevice(MicroSession source)
    {
        if (source != session) return;
        Disconnect();
    }

    void ShowModeHint()
    {
        wrongMode = true;
        StopKeyboardSearch();
        if (modeDismissed) return;
        ModeHint.Visibility = Visibility.Visible;
    }

    void DismissModeClick(object sender, RoutedEventArgs e)
    {
        modeDismissed = true;
        ModeHint.Visibility = Visibility.Collapsed;
    }

    void ShowPermission(bool waiting)
    {
        if (waiting == (HeartHint.Visibility == Visibility.Visible)) return;
        if (waiting)
        {
            permissionDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wrongMode = false;
            ModeHint.Visibility = Visibility.Collapsed;
        }
        else
        {
            permissionDone?.TrySetResult();
            permissionDone = null;
        }
        HeartHint.Visibility = HeartRing.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        PermissionLamp.Visibility = Guide.PermissionLamp.Visibility = HeartHint.Visibility;
        RefreshInput();
        if (pane == Guide && keyboardSearch != null) return;
        if (pane == Guide && waiting)
            Guide.Progress("水色に光ったら ❤ を押してください", "本体の設定を確認しています。", "許可を待っています…", Diagram.Home);
        else if (pane == Guide)
            Guide.Progress("Micro を確認しています", "そのままお待ちください。", "設定を読み込んでいます…");
    }

    async void ToggleConnection(object sender, RoutedEventArgs e)
    {
        HideMenus();
        if (busy || keyboardSearch != null) return;
        if (session != null)
        {
            paused = true;
            settingsId = null;
            Disconnect();
            Notify("本体の自動接続を一時停止しました。右上の接続メニューから再開できます。");
            return;
        }
        paused = false;
        _ = automatic?.CancelAsync();
        ShowPermission(false);
        ModeHint.Visibility = Visibility.Collapsed;
        modeDismissed = false;
        using var request = new CancellationTokenSource();
        operation = request;
        RefreshConnection();
        try { await ConnectWithGuideAsync(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // 閉じた画面を、遅れて届いた探索結果で開き直さない。
        }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested) Notify(ex.Message);
        }
        finally
        {
            operation = null;
            ShowPermission(false);
            if (pane == Guide) ClosePane();
            RefreshConnection();
        }
    }

    async Task OpenGuideAsync(CancellationToken ct)
    {
        // 探索中に始めたキー入力や保存確認を途中で閉じない。
        while (pane != Guide && paneClosed != null)
            await paneClosed.Task.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (pane != Guide) ShowPane(Guide);
    }

    // 複数台を検出した後や前回の相手が消えた場合、残りの 1 台を勝手に選ばない。
    MicroCandidate? SettingsTarget(MicroCandidate[] devices, string? previous)
    {
        if (previous != null) return devices.FirstOrDefault(d => d.Id == previous);
        return !chooseSettings && devices.Length == 1 ? devices[0] : null;
    }

    async Task ConnectWithGuideAsync(CancellationToken ct)
    {
        string? previous = settingsId;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (pane == Guide)
                Guide.Progress("Micro を確認しています",
                    "本体を PC の近くに置いてください。", "設定を読み込んでいます…");
            bool missing = false;
            try
            {
                var devices = await FindSettingsAsync(ct);
                ct.ThrowIfCancellationRequested();
                missing = devices.Length == 0;
                if (missing) throw new IOException("設定用の Bluetooth 機器 80EL が見つかりません。");
                var target = SettingsTarget(devices, previous);
                if (target == null)
                {
                    chooseSettings = true;
                    await OpenGuideAsync(ct);
                    target = await Guide.ChooseAsync(devices, false, ct);
                    if (target == null) continue;
                    settingsId = target.Id;
                    chooseSettings = false;
                    Guide.Progress("Micro を確認しています", target.Label(devices), "設定を読み込んでいます…");
                }
                previous = target.Id;
                await ReadDeviceAsync(target, ct);
                return;
            }
            catch (WrongModeException)
            {
                ct.ThrowIfCancellationRequested();
                ShowModeHint();
                return;
            }
            catch (Exception e)
            {
                ct.ThrowIfCancellationRequested();
                bool unavailable = e is BluetoothUnavailableException or UnauthorizedAccessException;
                await OpenGuideAsync(ct);
                string title = unavailable ? "Bluetooth を確認してください" :
                    missing ? "Micro が見つかりません" : "Micro の設定を読み出せません";
                string body = unavailable ? "Windows の Bluetooth をオンにし、アクセスを許可してください。" :
                    missing ? "スイッチを K に合わせ、❤ で電源を入れてから、もう一度探してください。" :
                    "K モードを確認し、スマートフォンなどで開いている設定アプリを閉じてください。";
                string detail = e is OperationCanceledException or TimeoutException ? "通信がタイムアウトしました。" : e.Message;
                await Guide.AskAsync(ct, title, body, missing ? "もう一度探す" : "もう一度接続", detail);
            }
        }
    }

    async Task ReadDeviceAsync(MicroCandidate target, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        bool finished = false;
        IProgress<bool> waiting = new Progress<bool>(show =>
        {
            if (!finished && !ct.IsCancellationRequested) ShowPermission(show);
        });
        async Task Open()
        {
            var connection = await bluetooth.ConnectAsync(target, token);
            try
            {
                token.ThrowIfCancellationRequested();
                var micro = new MicroSession(connection);
                bool lost = false;
                connection.Disconnected += () => Dispatcher.InvokeAsync(() =>
                {
                    lost = true;
                    LostDevice(micro);
                });
                await micro.ConnectAsync(token, waiting.Report);
                if (!connection.Connected) throw new IOException("Micro の接続が切れました。");
                connection.ButtonsChanged += () => Dispatcher.InvokeAsync(() =>
                {
                    if (session == micro && !syncing && micro.ReportsEnabled)
                        ShowPressedButtons(connection.PressedButtons);
                });
                await Dispatcher.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    ct.ThrowIfCancellationRequested();
                    if (lost) throw new IOException("Micro の接続が切れました。");
                    session = micro;
                    settingsId = target.Id;
                    chooseSettings = wrongMode = modeDismissed = false;
                    ModeHint.Visibility = Visibility.Collapsed;
                    RefreshConnection();
                    if (!micro.ReportsEnabled) Notify("ボタンの入力表示を開始できませんでした。");
                });
            }
            catch { Release(connection); throw; }
        }
        try { await Task.Run(Open, token).WaitAsync(token); }
        finally
        {
            finished = true;
            if (!ct.IsCancellationRequested) ShowPermission(false);
        }
    }

    async void SyncClick(object sender, RoutedEventArgs e)
    {
        if (busy || changingInput || session is not { } active || active.Matches(Current.Draft)) return;
        if (Current.Dirty)
        {
            if (await Ask("変更を保存して本体に同期しますか？", Current.DisplayName, "保存して同期") != Answer.Confirm) return;
            if (!await SaveAsync()) return;
        }
        if (session != active || busy || changingInput) return;
        syncing = true;
        operation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = operation.Token;
        RefreshConnection();
        try
        {
            // モード確認中に同期が押されたら、同じ特性への要求を直列にする。
            if (probe != null) await probe.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var stored = ProfileStore.Read(Path.Combine(store.Folder, Current.FileName));
            if (!stored.SameAs(Current.Original))
                throw new IOException("PC の保存内容が変わりました。保存フォルダーを再読み込みしてください。");
            bool changed = await Task.Run(() => active.SyncAsync(stored, data => store.Backup(data), ct), ct).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            string message = changed ? "本体に同期しました" : "本体と一致しています";
            Notify(active.ReportsEnabled ? message : message + "。ボタンの入力表示は利用できません。");
        }
        catch (Exception ex)
        {
            Disconnect();
            if (ex is WrongModeException) { ShowModeHint(); return; }
            string message = ex is OperationCanceledException or TimeoutException ?
                "Micro からの応答を確認できません。" : ex.Message;
            await ErrorAsync(message + "\n同期は未確認です。再接続して本体の設定をご確認ください。");
        }
        finally
        {
            operation.Dispose();
            operation = null;
            syncing = false;
            RefreshConnection();
        }
    }
}
