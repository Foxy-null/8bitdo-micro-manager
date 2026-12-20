using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media.Animation;
using Windows.Devices.Enumeration;

namespace MicroManager;

public partial class MainWindow
{
    CancellationTokenSource? keyboardSearch;
    TaskCompletionSource? inputAction, registrationLost;
    MicroCandidate? inputTarget;
    bool inputReady, changingInput, checkingKeyboard;

    internal async Task CheckKeyboardAsync()
    {
        if (checkingKeyboard) return;
        checkingKeyboard = true;
        try
        {
            var pending = registrationLost;
            var registered = await RunBluetoothAsync(bluetooth.FindPairedKeyboardsAsync, 5, lifetime.Token);
            // 再接続中に取得した一覧で、再接続後の登録が消えたと判断しない。
            if (pending != registrationLost) return;
            var target = inputTarget;
            inputReady = registered.Any(k => k.Ready && (target == null || target.SameDevice(k)));
            if (target is { Paired: true } && !registered.Any(target.SameDevice))
                registrationLost?.TrySetResult();
            if (inputReady && !changingInput) StopKeyboardSearch();
        }
        catch (Exception e)
        {
            inputReady = false;
            System.Diagnostics.Debug.WriteLine(e);
        }
        finally
        {
            checkingKeyboard = false;
            RefreshInput();
        }
    }

    void RefreshInput()
    {
        InputLabel.Text = inputReady ? "このPCで入力できます" : "このPCで使う";
        InputIcon.Text = inputReady ? "\uE73E" : "\uE702";
        AutomationProperties.SetName(UseHere, InputLabel.Text);
        UseHere.IsEnabled = !busy && keyboardSearch == null;
        InputHelp.Visibility = inputReady ? Visibility.Visible : Visibility.Collapsed;
        bool guiding = keyboardSearch != null && permissionDone == null && !wrongMode;
        InputActions.Visibility = guiding ? Visibility.Collapsed : Visibility.Visible;
        InputGuide.Visibility = guiding ? Visibility.Visible : Visibility.Collapsed;
        UpdateHeaderWidth();

        // 水色の許可待ちを優先。読み出しだけ完了したら青の点滅、入力可能なら点灯。
        Lamp.Visibility = permissionDone == null && (session != null || inputReady) ? Visibility.Visible : Visibility.Collapsed;
        bool blink = Lamp.Visibility == Visibility.Visible && !inputReady;
        if (blink == Lamp.HasAnimatedProperties) return;
        Lamp.BeginAnimation(OpacityProperty, blink ? new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(2), RepeatBehavior = RepeatBehavior.Forever,
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(1, TimeSpan.Zero),
                new DiscreteDoubleKeyFrame(0, TimeSpan.FromSeconds(1))
            }
        } : null);
    }

    void ResizeHeader(object sender, SizeChangedEventArgs e) => UpdateHeaderWidth();

    void UpdateHeaderWidth() => AppearanceTools.Visibility =
        InputGuide.Visibility == Visibility.Visible && Main.ActualWidth < 920 ? Visibility.Collapsed : Visibility.Visible;

    void BluetoothSettingsClick(object sender, RoutedEventArgs e)
    {
        HideMenus();
        try { ConnectionGuide.OpenBluetoothSettings(); }
        catch (Exception) { Notify("Windows の設定から「Bluetooth とデバイス」を開いてください。"); }
    }

    void InputHelpClick(object sender, RoutedEventArgs e)
    {
        HideMenus();
        Notify("本体の電源を入れ直し、青く点灯したら、文字を割り当てたボタンをメモ帳で試してください。");
    }

    void LaterClick(object sender, RoutedEventArgs e) => StopKeyboardSearch();
    void StopKeyboardSearch() => _ = keyboardSearch?.CancelAsync();
    void InputActionClick(object sender, RoutedEventArgs e) => inputAction?.TrySetResult();

    void ShowInput(string title, string detail, bool picture = false)
    {
        InputTitle.Text = title;
        InputDetail.Text = detail;
        PairMark.Visibility = picture ? Visibility.Visible : Visibility.Collapsed;
        InputAction.Visibility = Visibility.Collapsed;
        Later.Visibility = changingInput ? Visibility.Collapsed : Visibility.Visible;
    }

    async Task AskInputAsync(string title, string detail, string action, CancellationToken ct)
    {
        ShowInput(title, detail);
        InputAction.Content = action;
        InputAction.Visibility = Visibility.Visible;
        inputAction = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await inputAction.Task.WaitAsync(ct); }
        finally
        {
            inputAction = null;
            InputAction.Visibility = Visibility.Collapsed;
        }
    }

    async void UseHereClick(object sender, RoutedEventArgs args)
    {
        if (inputReady) { ShowMenu(sender, args); return; }
        if (wrongMode) { ModeHint.Visibility = Visibility.Visible; return; }
        if (keyboardSearch != null || busy) return;
        using var search = new CancellationTokenSource();
        keyboardSearch = search;
        RefreshBluetooth();
        var ct = search.Token;
        try
        {
            MicroCandidate? restore = null;
            while (true)
            {
                await WaitForEditorAsync(ct);
                string title = "Micro に接続できませんでした";
                string detail = "青いランプが速く点滅しているか確認してください。";
                try
                {
                    var target = restore ?? await SelectKeyboardAsync(ct);
                    if (target == null)
                    {
                        title = "Micro が見つかりません";
                        detail = "電源と K モードを確認してください。";
                    }
                    else
                    {
                        inputTarget = target;
                        if (target.Paired) inputTarget = await CheckTargetAsync(target, restore != null, ct);
                        await ConnectInputAsync(inputTarget, ct);
                        // 入力可能なら監視側が案内を閉じる。ここから先に進むのは登録が消えたときだけ。
                        await WaitForRegistrationLossAsync(ct);
                        restore = target;
                        continue;
                    }
                }
                catch (Exception e)
                {
                    ct.ThrowIfCancellationRequested();
                    System.Diagnostics.Debug.WriteLine(e);
                    if (e is BluetoothUnavailableException or UnauthorizedAccessException)
                        detail = "Windows の Bluetooth 設定を確認してください。";
                    else if (e is IOException) detail = e.Message;
                }
                finally { findingKeyboardAlone = false; }

                restore = null;
                await AskInputAsync(title, detail, "もう一度", ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            keyboardSearch = null;
            inputTarget = null;
            RefreshBluetooth();
        }
    }

    async Task WaitForRegistrationLossAsync(CancellationToken ct)
    {
        ShowInput("接続を確認しています…", "そのまま編集できます。");
        registrationLost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await CheckKeyboardAsync();
            await registrationLost.Task.WaitAsync(TimeSpan.FromSeconds(35), ct);
        }
        finally { registrationLost = null; }
    }

    async Task WaitForEditorAsync(CancellationToken ct)
    {
        // キー入力、名前の編集中や、同期待ちの間に Windows の確認を割り込ませない。
        while (permissionDone != null || paneClosed != null || busy)
        {
            Task? pending = permissionDone?.Task ?? (Task?)paneClosed?.Task;
            if (pending != null) await pending.WaitAsync(ct);
            else await Task.Delay(100, ct);
        }
        ct.ThrowIfCancellationRequested();
    }

    async Task<MicroCandidate?> SelectKeyboardAsync(CancellationToken ct)
    {
        if (session == null && inputTarget == null)
        {
            ShowInput("電源が切れていたら ❤ を押してください", "Micro を探しています…");
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            await WaitForEditorAsync(ct);
        }
        bool retried = false;
        while (true)
        {
            ShowInput("本体下側の丸いボタンを1秒長押し", "青いランプが速く点滅したら指を離します。", picture: true);
            bool seen = false, scanning = true;
            var progress = new Progress<int>(count =>
            {
                if (!scanning || ct.IsCancellationRequested || count == 0) return;
                seen = true;
                ShowInput("Micro が見つかりました", "ほかの Micro を確認しています…");
            });
            MicroCandidate[] found;
            try { found = await RunBluetoothAsync(token => bluetooth.FindKeyboardsAsync(progress, token), 48, ct); }
            finally { scanning = false; }
            ct.ThrowIfCancellationRequested();
            // 探索中に入力側が消える個体だけ、一度設定通信を休止して探し直す。
            if (seen && found.Length == 0 && session != null && !busy && !retried)
            {
                retried = findingKeyboardAlone = true;
                ReleaseSettings();
                continue;
            }
            found = found.Where(k => k.Present && (k.Paired || k.CanPair)).ToArray();
            if (inputTarget != null) return found.SingleOrDefault(inputTarget.SameDevice);
            if (found.Length < 2) return found.SingleOrDefault();
            findingKeyboardAlone = false;

            await AskInputAsync("使う Micro を選んでください", $"{found.Length} 台見つかりました。", "選ぶ", ct);
            await WaitForEditorAsync(ct);
            await OpenGuideAsync(ct);
            try
            {
                var choice = await Guide.ChooseAsync(found, true, ct);
                if (choice != null) return choice;
            }
            finally { if (pane == Guide) ClosePane(Answer.Confirm); }
        }
    }

    async Task<MicroCandidate> CheckTargetAsync(MicroCandidate target, bool restoring, CancellationToken ct)
    {
        findingKeyboardAlone = false;
        if (restoring)
            ShowInput("キーボードを再登録しています…",
                "青いランプが速く点滅していなければ、丸いボタンを1秒長押ししてください。", picture: true);
        else
            ShowInput("Micro の応答を確認しています…", "青いランプが速く点滅しているか確認してください。");

        // 編集や同期を待った場合は、待機前の応答を使わない。
        do
        {
            await WaitForEditorAsync(ct);
            var found = await RunBluetoothAsync(token =>
                bluetooth.FindKeyboardsAsync(new Progress<int>(), token, target), 48, ct);
            // 再接続の前後どちらで登録が消えても、未登録で戻った同じ本体だけを登録する。
            var unpaired = found.SingleOrDefault(k => target.SameDevice(k) && k.Present && !k.Paired && k.CanPair);
            if (unpaired != null) return unpaired;
            if (restoring)
                throw new IOException("同じ Micro の丸いボタンを1秒長押しし、青いランプを速く点滅させてください。");
            if (found.Length != 1 || !found[0].RespondedSince(target))
                throw new IOException("本体の応答を確認できませんでした。");
            target = found[0];
        } while (busy || pane != null || permissionDone != null);
        return target;
    }

    async Task ConnectInputAsync(MicroCandidate target, CancellationToken ct)
    {
        if (!target.Paired) await WaitForEditorAsync(ct);
        ct.ThrowIfCancellationRequested();
        changingInput = true;
        ShowInput(target.Paired ? "キーボードをつなぎ直しています…" : "接続しています…",
            "Windows の確認画面が出たら、機器名を確認してください。");
        RefreshActions();
        try
        {
            if (target.Paired)
            {
                // 無効化後の再有効化が済むまで終了を待つ。途中で WaitAsync から抜けない。
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                try { await Task.Run(() => bluetooth.ReconnectAsync(target, limit.Token), ct); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // 再有効化の途中で登録が消えた場合も、同じ再登録処理に進む。
                    var registered = await RunBluetoothAsync(bluetooth.FindPairedKeyboardsAsync, 5, ct);
                    if (registered.Any(target.SameDevice)) throw;
                }
            }
            else
            {
                var result = await RunBluetoothAsync(token => bluetooth.PairAsync(target, token), 60, ct);
                if (result == DevicePairingResultStatus.PairingCanceled)
                {
                    StopKeyboardSearch();
                    ct.ThrowIfCancellationRequested();
                }
                if (result == DevicePairingResultStatus.AccessDenied) throw new UnauthorizedAccessException();
                if (result is not (DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired))
                    throw new InvalidOperationException(result.ToString());
            }
        }
        finally
        {
            changingInput = findingKeyboardAlone = false;
            RefreshActions();
        }
    }
}
