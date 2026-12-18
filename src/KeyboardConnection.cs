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
            var registered = await RunBluetoothAsync(bluetooth.FindPairedKeyboardsAsync, 5, lifetime.Token);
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
            while (true)
            {
                await WaitForEditorAsync(ct);
                string title = "Micro に接続できませんでした";
                string detail = "青いランプが速く点滅しているか確認してください。";
                try
                {
                    var target = await SelectKeyboardAsync(ct);
                    if (target == null)
                    {
                        title = "Micro が見つかりません";
                        detail = "電源と K モードを確認してください。";
                    }
                    else
                    {
                        inputTarget = target;
                        await ConnectInputAsync(target, ct);
                        await WaitForInputAsync(ct);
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

    async Task WaitForInputAsync(CancellationToken ct)
    {
        ShowInput("接続を確認しています…", "そのまま編集できます。");
        // 入力可能なら CheckKeyboardAsync が案内を閉じる。登録が遅れて消える場合もある。
        registrationLost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await CheckKeyboardAsync();
            await registrationLost.Task.WaitAsync(TimeSpan.FromSeconds(35), ct);
        }
        finally { registrationLost = null; }

        await AskInputAsync("このPCから Micro の登録が消えました",
            "同じ Micro をもう一度登録できます。", "登録し直す", ct);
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

    async Task ConnectInputAsync(MicroCandidate target, CancellationToken ct)
    {
        if (target.Paired)
        {
            findingKeyboardAlone = false;
            await AskInputAsync("このPCにつなぎ直しますか？",
                "接続に失敗すると、Windows から\nMicro の登録が消えることがあります。", "つなぎ直す", ct);
            ShowInput("Micro の応答を確認しています…", "青いランプが速く点滅しているか確認してください。");
            // 探索中に編集や同期が始まった場合も、待機前の応答は使わない。
            do
            {
                await WaitForEditorAsync(ct);
                var found = await RunBluetoothAsync(token =>
                    bluetooth.FindKeyboardsAsync(new Progress<int>(), token, target), 48, ct);
                if (found.Length != 1 || !found[0].RespondedSince(target))
                    throw new IOException("本体の応答を確認できませんでした。");
                target = found[0];
            } while (busy || pane != null || permissionDone != null);
        }
        else await WaitForEditorAsync(ct);
        ct.ThrowIfCancellationRequested();
        changingInput = true;
        ShowInput("接続しています…", "Windows の確認画面が出たら、機器名を確認してください。");
        RefreshActions();
        try
        {
            if (target.Paired)
            {
                // 無効化後の再有効化が済むまで終了を待つ。途中で WaitAsync から抜けない。
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                await Task.Run(() => bluetooth.ReconnectAsync(target, limit.Token), ct);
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
