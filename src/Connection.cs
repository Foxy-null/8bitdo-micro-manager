using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using Windows.Devices.Enumeration;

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
        Lamp.Visibility = online ? Visibility.Visible : Visibility.Collapsed;
        ShowPressedButtons(!syncing && session is { ReportsEnabled: true } ? session.Link.PressedButtons : 0);
        RefreshActions();
        RefreshBluetooth();
    }

    void RefreshBluetooth()
    {
        bool online = session != null;
        Bluetooth.IsEnabled = !busy && (online || !pairing);
        Bluetooth.SetResourceReference(BackgroundProperty, online ? "BlueTint" : "Surface");
        Bluetooth.SetResourceReference(ForegroundProperty, online ? "Blue" : "Ink");
        Bluetooth.SetResourceReference(BorderBrushProperty, online ? "Blue" : "Edge");
        string help = online ? "設定の接続を解除して自動接続を一時停止" :
            paused ? "Micro の自動接続を再開" : "Micro を接続・ペアリング";
        if (!paused && !wrongMode)
            help += keyboard?.Connected == true ? "\nキーボードは接続済みです。" :
                keyboard != null ? "\nキーボードは登録済みです。接続を待っています。" : "";
        Bluetooth.ToolTip = help;
        AutomationProperties.SetName(Bluetooth, help);
        string? action = chooseSettings ? "Micro を選ぶ" :
            keyboardChoices != null ? "キーボードを選ぶ" :
            pairing ? "キーボード登録中…" :
            !online || keyboard?.Connected == true ? null :
            keyboard != null ? "キーボードを確認" : "キーボードを接続";
        SelectMicro.Visibility = action != null && !paused ? Visibility.Visible : Visibility.Collapsed;
        SelectMicro.IsEnabled = !busy && !pairing;
        SelectMicro.Content = action;
        if (!notice.IsEnabled) Status.Text = ConnectionStatus();
    }

    string ConnectionStatus()
    {
        if (paused || busy || wrongMode || chooseSettings || keyboardChoices != null || pairing) return "";
        if (findingKeyboardAlone) return "キーボードを探しています。探索後に設定用の接続を再開します。";
        if (session == null) return keyboard == null ? "" : "キーボードは登録済みです。設定用の Micro を探しています。";
        if (keyboard != null) return keyboard.Connected ? "" : "登録済みのキーボードの接続を待っています。";
        return autoPairBlocked ? "「キーボードを接続」から登録を再試行できます。" :
            "キーボードを使うには、下側面の丸いボタンを 1 秒長押ししてください。";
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
        ShowModeHint(false);
    }

    void ShowModeHint(bool confirmed)
    {
        wrongMode = confirmed;
        if (confirmed) StopKeyboardSearch();
        keyboardChoices = null;
        RefreshBluetooth();
        // 丸いボタンでペアリングを始めたときにも一時的に 80EL が切れる。
        if (modeDismissed || pairing) return;
        ModeDetail.Text = confirmed ? "下側面のスイッチを右端に合わせると、自動で再接続します。" :
            "接続が切れました。すでに K の場合は、❤ で電源を入れてください。";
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
        if (pane == Guide && waiting)
            Guide.Progress("水色に光ったら ❤ を押してください", "本体の設定を確認しています。", "許可を待っています…", Diagram.Home);
        else if (pane == Guide)
            Guide.Progress("Micro を確認しています", "そのままお待ちください。", "設定を読み込んでいます…");
    }

    async void ToggleConnection(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        StopKeyboardSearch();
        var choices = keyboardChoices;
        keyboardChoices = null;
        if (session != null && sender == Bluetooth)
        {
            paused = true;
            settingsId = retriedWithoutSettings = null;
            keyboard = null;
            Disconnect();
            Notify("自動接続を一時停止しました。Bluetooth ボタンで再開できます。");
            return;
        }
        paused = false;
        if (session == null) _ = automatic?.CancelAsync();
        ShowPermission(false);
        ModeHint.Visibility = SelectMicro.Visibility = Visibility.Collapsed;
        modeDismissed = false;
        using var request = new CancellationTokenSource();
        operation = request;
        RefreshConnection();
        try
        {
            bool registered = false;
            if (sender == SelectMicro && (choices != null || session != null))
            {
                await OpenGuideAsync(request.Token);
                if (choices == null && keyboard != null)
                {
                    await Guide.AskAsync(request.Token, "キーボードは登録済みです",
                        "Windows で 8BitDo Micro gamepad の接続を確認してください。設定の接続は維持されます。",
                        "接続を再確認", settings: true);
                    return;
                }
                registered = await RegisterKeyboardAsync(request.Token, choices);
                if (!registered || session != null) return;
            }
            await ConnectWithGuideAsync(request.Token, registered);
        }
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
            if (session != null) StartKeyboardSearch();
        }
    }

    async Task OpenGuideAsync(CancellationToken ct)
    {
        // 探索中に始めたキー入力や保存確認を途中で閉じない。
        while (pane != Guide && paneClosed != null)
            await paneClosed.Task.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        Guide.Step.Visibility = session == null ? Visibility.Visible : Visibility.Collapsed;
        if (pane != Guide) ShowPane(Guide);
    }

    // 複数台を検出した後や前回の相手が消えた場合、残りの 1 台を勝手に選ばない。
    MicroCandidate? SettingsTarget(MicroCandidate[] devices, string? previous)
    {
        if (previous != null) return devices.FirstOrDefault(d => d.Id == previous);
        return !chooseSettings && devices.Length == 1 ? devices[0] : null;
    }

    async Task ConnectWithGuideAsync(CancellationToken ct, bool registered)
    {
        string? previous = settingsId;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (pane == Guide)
                Guide.Progress(registered ? "キーボードは登録済みです" : "Micro を確認しています",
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
                ShowModeHint(true);
                return;
            }
            catch (Exception e)
            {
                ct.ThrowIfCancellationRequested();
                bool unavailable = e is BluetoothUnavailableException or UnauthorizedAccessException;
                if (!registered && !unavailable)
                {
                    await CheckRegistrationAsync(ct);
                    registered = keyboard != null;
                }
                await OpenGuideAsync(ct);
                string title = registered ? "キーボードは登録済みです" :
                    unavailable ? "Bluetooth を確認してください" :
                    missing ? "Micro が見つかりません" : "Micro の設定を読み出せません";
                string body = unavailable ? "Windows の Bluetooth をオンにし、アクセスを許可してください。" :
                    missing ? "スイッチを K に合わせ、❤ で電源を入れてから、もう一度探してください。" :
                    "K モードを確認し、スマートフォンなどで開いている設定アプリを閉じてください。";
                if (registered) body = "Micro の設定はまだ読み出せません。" + body;
                string detail = e is OperationCanceledException or TimeoutException ? "通信がタイムアウトしました。" : e.Message;
                var action = await Guide.AskAsync(ct, title, body, registered ? "設定をもう一度読み込む" :
                    missing ? "もう一度探す" : "もう一度接続", detail: detail, add: !registered && !unavailable,
                    settings: registered || unavailable);
                if (action == GuideAction.Add)
                {
                    if (!await RegisterKeyboardAsync(ct)) return;
                    registered = true;
                }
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

    async Task<bool> RegisterKeyboardAsync(CancellationToken ct, MicroCandidate[]? found = null)
    {
        autoPairBlocked = true;
        if (found == null && session == null)
        {
            GuideAction start;
            do
            {
                await Guide.AskAsync(ct, "スイッチを K に合わせる",
                    "本体の下側面にあるスイッチを右端の K に合わせてください。", "次へ", Diagram.Mode);
                start = await Guide.AskAsync(ct, "❤ を押して電源を入れる",
                    "電源が入っていれば、そのまま進めます。次の画面で 1 台だけ見つかったときは、自動で Windows に登録を依頼します。",
                    "探索を始める", Diagram.Home);
            } while (start == GuideAction.Back);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var devices = found ?? await ScanKeyboardsAsync(ct);
                found = null;
                ct.ThrowIfCancellationRequested();
                if (devices.Length == 0)
                {
                    await Guide.AskAsync(ct, "ペアリング待ちの Micro が見つかりません",
                        "K に合わせ、ランプが速く点滅していることを確認してください。", "もう一度探す",
                        Diagram.Pair, settings: true);
                    continue;
                }
                var target = devices.Length == 1 ? devices[0] : await Guide.ChooseAsync(devices, true, ct);
                ct.ThrowIfCancellationRequested();
                if (target == null) continue;
                DevicePairingResultStatus status;
                if (target.Paired) status = DevicePairingResultStatus.AlreadyPaired;
                else if (!target.CanPair) status = DevicePairingResultStatus.NotReadyToPair;
                else
                {
                    Guide.Progress("Windows でペアリング中",
                        "確認画面が表示されたら、機器名を確認して許可してください。",
                        WindowsBluetooth.KeyboardName + "　" + target.Label(devices));
                    status = await PairAsync(target, ct);
                    ct.ThrowIfCancellationRequested();
                }
                if (status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                {
                    Registered(target);
                    return true;
                }
                if (status == DevicePairingResultStatus.PairingCanceled)
                {
                    Notify("ペアリングをキャンセルしました。");
                    return false;
                }
                throw new IOException($"Windows のペアリング結果（{status}）");
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                await Guide.AskAsync(ct, "キーボードを登録できません",
                    "Windows の Bluetooth 設定と本体のランプを確認してから、もう一度お試しください。",
                    "もう一度探す", detail: ex is TimeoutException ? "探索が時間内に完了しませんでした。" : ex.Message,
                    settings: true);
            }
        }
    }

    async Task<MicroCandidate[]> ScanKeyboardsAsync(CancellationToken ct)
    {
        // 手動の再探索でも入力側が見えるようにし、終了後は同じ設定先に戻る。
        if (session != null) ReleaseSettings();
        Guide.Progress("丸いボタンを 1 秒長押し",
            "下側面のスイッチの右にあります。前面のランプが速く点滅したら指を離します。",
            "Micro を探しています…", Diagram.Pair);
        bool scanning = true;
        var progress = new Progress<int>(count =>
        {
            if (!scanning || ct.IsCancellationRequested) return;
            Guide.WorkLabel.Text = count switch
            {
                0 => "Micro を探しています…",
                1 => "1 台見つかりました。ほかの Micro を確認中…",
                _ => $"{count} 台見つかりました。探索しています…"
            };
        });
        try { return await FindKeyboardsAsync(progress, ct); }
        finally { scanning = false; }
    }

    async void SyncClick(object sender, RoutedEventArgs e)
    {
        if (busy || session is not { } active || active.Matches(Current.Draft)) return;
        if (Current.Dirty)
        {
            if (await Ask("変更を保存して本体に同期しますか？", Current.DisplayName, "保存して同期") != Answer.Confirm) return;
            if (!await SaveAsync()) return;
        }
        if (session != active || busy) return;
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
            string message = changed ? "同期しました" : "本体と一致しています";
            Notify(active.ReportsEnabled ? message : message + "。ボタンの入力表示は利用できません。");
        }
        catch (Exception ex)
        {
            Disconnect();
            if (ex is WrongModeException) { ShowModeHint(true); return; }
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
