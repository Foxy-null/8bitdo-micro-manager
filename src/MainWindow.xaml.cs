using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MicroManager;

public partial class MainWindow : Window
{
    readonly ProfileStore store;
    readonly DispatcherTimer notice = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly List<Slot> profiles = [];
    Preferences prefs = new();
    internal Slot Current { get; private set; } = null!;
    bool allowClose, invalidSettings;
    enum Answer { Cancel, Confirm, Discard }
    TaskCompletionSource<Answer>? paneClosed;
    FrameworkElement? pane;

    public MainWindow() : this(new ProfileStore(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "8bitdo-micro-manager"))) { }

    internal MainWindow(ProfileStore storage, IMicroBluetooth? radio = null, bool autoStart = true)
    {
        InitializeComponent();
        bluetooth = radio ?? new WindowsBluetooth();
        Guide.Canceled += () => ClosePane();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Shade.MouseLeave += (_, _) => { pressedOnUndo = null; StopHold(); };
        holdTimer.Tick += TickHold;
        store = storage;
        string? error = null;
        try { prefs = store.LoadSettings(); }
        catch (Exception e) { invalidSettings = true; error = "外観設定を読み込めません。\n" + e.Message; }

        ApplyTheme();
        BuildBoard();
        try { profiles.AddRange(store.Load(prefs.Order, prefs.Selected, message => error ??= message)); }
        catch (Exception e) { error = e.Message; }
        SelectInitial(prefs.Selected);
        RefreshConnection();
        notice.Tick += (_, _) => { notice.Stop(); Status.Text = ""; };
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
            ApplyTheme();
        };
        Loaded += async (_, _) =>
        {
            if (error != null) await ErrorAsync(error);
            if (autoStart && IsLoaded) await MonitorAsync();
        };
        Deactivated += (_, _) =>
        {
            HideMenus();
            StopHold();
            if (pane == CapturePane) ClosePane();
        };
        Closed += (_, _) => { notice.Stop(); StopHold(); StopMonitoring(); Disconnect(); };
    }

    void SelectInitial(string file)
    {
        if (profiles.Count == 0) profiles.Add(Slot.Create(Profile.New(Profile.DefaultName)));
        // 割り当てが異なる「標準」は、ファイルを変更せずに表示名で区別する。
        foreach (var item in profiles.Where(s => s.DisplayName == Profile.DefaultName).Skip(1))
            item.DisplayName = UniqueName(Profile.DefaultName);
        Current = profiles.Find(s => s.FileName == file)
            ?? profiles.Find(s => s.DisplayName == Profile.DefaultName) ?? profiles[0];
        RefreshDraft();
    }

    void Notify(string message)
    {
        notice.Stop();
        Status.Text = message;
        notice.Start();
    }

    void Persist()
    {
        prefs.Order = profiles.Select(s => s.FileName).ToArray();
        prefs.Selected = Current.FileName;
        if (invalidSettings) { Notify("設定ファイルを修正するまで外観と並び順は保存されません。"); return; }
        try { store.SaveSettings(prefs); }
        catch (Exception e) { Notify($"アプリ設定の保存に失敗しました。{e.Message}"); }
    }

    void ShowPane(FrameworkElement next)
    {
        HideMenus();
        paneClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pane = next;
        Main.Effect = new BlurEffect { Radius = 12 };
        Main.IsHitTestVisible = false;
        Shade.Visibility = next.Visibility = Visibility.Visible;
        InputMethod.SetIsInputMethodEnabled(Shade, next != CapturePane);
        Shade.Focus();
    }

    void ClosePane(Answer answer = Answer.Cancel)
    {
        if (pane == CapturePane) StopAssignmentKeyboard();
        if (pane == Guide && answer == Answer.Cancel)
        {
            _ = operation?.CancelAsync();
            StopKeyboardSearch();
        }
        StopHold();
        chord.Clear();
        pressedOnUndo = null;
        if (pane != null) pane.Visibility = Visibility.Collapsed;
        pane = null;
        Shade.Visibility = Visibility.Collapsed;
        Main.Effect = null;
        Main.IsHitTestVisible = true;
        paneClosed?.TrySetResult(answer);
        paneClosed = null;
    }

    void CancelDialog(object sender, RoutedEventArgs e) => ClosePane();
    void AnswerClick(object sender, RoutedEventArgs e) => ClosePane(sender == ConfirmChoice ? Answer.Confirm : Answer.Discard);

    Task<Answer> Ask(string title, string detail, string accept, string? name = null, bool cancel = true, bool discard = false)
    {
        Question.Text = title;
        Detail.Text = detail;
        NameField.Visibility = name == null ? Visibility.Collapsed : Visibility.Visible;
        NameField.Text = name ?? "";
        CheckName(null, null);
        DiscardChoice.Visibility = discard ? Visibility.Visible : Visibility.Collapsed;
        CancelChoice.Visibility = cancel ? Visibility.Visible : Visibility.Collapsed;
        ConfirmChoice.Content = accept;
        ConfirmChoice.IsDefault = name != null;
        ShowPane(QuestionPane);
        if (name != null) { NameField.Focus(); NameField.SelectAll(); }
        else if (cancel) CancelChoice.Focus();
        else ConfirmChoice.Focus();
        return paneClosed!.Task;
    }

    Task ErrorAsync(string message) => Ask("処理を完了できませんでした", message, "閉じる", cancel: false);

    Slot? renaming;
    string? copySourceName;
    bool NameExists(string name) => profiles.Any(p => p != renaming &&
        p.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase));

    void CheckName(object? sender, TextChangedEventArgs? e)
    {
        string text = NameField.Text.Trim();
        bool unchanged = text == copySourceName || text == renaming?.DisplayName;
        NameHint.Text = NameField.Visibility != Visibility.Visible ? "" :
            !Profile.ValidName(text) ? "名前を入力してください。" :
            !unchanged && NameExists(text) ? "この名前は使用されています。" : "";
        ConfirmChoice.IsEnabled = NameHint.Text == "" && !unchanged;
    }

    async Task RenameAsync(Slot item)
    {
        renaming = item;
        try
        {
            if (await Ask("プロファイル名を変更", "", "変更", name: item.DisplayName) != Answer.Confirm) return;
            store.Rename(item, NameField.Text.Trim());
            RefreshDraft();
            Notify("プロファイル名を変更しました");
        }
        catch (Exception e) { await ErrorAsync(e.Message); }
        finally { renaming = null; }
    }

    async Task DuplicateAsync(Slot source)
    {
        copySourceName = source.DisplayName;
        try
        {
            string detail = (source.Dirty ? "未保存の変更も含めて複製します。" : "") + "新しい名前を入力してください。";
            if (await Ask("プロファイルを複製", detail, "複製", name: copySourceName) != Answer.Confirm) return;
            var copy = Slot.Create(source.Draft with { Name = NameField.Text.Trim() });
            store.Save(copy);
            profiles.Insert(profiles.IndexOf(source) + 1, copy);
            // 未保存の変更があるときだけ、元のプロファイルを開いたままにする。
            if (Current.Dirty) Persist();
            else SelectProfile(copy);
            Notify($"「{copy.Draft.Name}」を作成しました");
        }
        catch (Exception e) { await ErrorAsync(e.Message); }
        finally { copySourceName = null; }
    }

    async Task DeleteAsync(Slot item)
    {
        string detail = item.IsNew ? "未保存のプロファイルを破棄します。" :
            "PC の保存フォルダーからファイルを削除します。" + (item.Dirty ? "未保存の変更も失われます。" : "");
        if (await Ask($"「{item.DisplayName}」を削除しますか？", detail, "削除") != Answer.Confirm) return;
        try
        {
            store.Delete(item);
            int index = profiles.IndexOf(item);
            profiles.RemoveAt(index);
            if (item == Current)
                SelectInitial(profiles.Count == 0 ? "" : profiles[Math.Min(index, profiles.Count - 1)].FileName);
            Persist();
            Notify("プロファイルを削除しました");
        }
        catch (Exception e) { await ErrorAsync(e.Message); }
    }

    async Task<bool> SaveAsync()
    {
        try
        {
            store.Save(Current);
            Persist();
            RefreshDraft();
            Notify("保存しました");
            return true;
        }
        catch (Exception e) { await ErrorAsync(e.Message); return false; }
    }

    async void SaveClick(object sender, RoutedEventArgs e) => await SaveAsync();

    async Task<bool> CanLeaveAsync()
    {
        if (!Current.Dirty) return true;
        var answer = await Ask("変更を保存しますか？", $"「{Current.DisplayName}」に未保存の変更があります。", "保存", discard: true);
        return answer == Answer.Discard || (answer == Answer.Confirm && await SaveAsync());
    }

    async Task SelectAsync(Slot slot)
    {
        HideMenus();
        if (slot == Current || !await CanLeaveAsync()) return;
        SelectProfile(slot);
    }

    void SelectProfile(Slot slot)
    {
        if (Current.IsNew) profiles.Remove(Current);
        else Current.Discard();
        if (!profiles.Contains(slot)) profiles.Add(slot);
        Current = slot;
        RefreshDraft();
        Persist();
    }

    string UniqueName(string name)
    {
        if (!NameExists(name)) return name;
        string prefix = name.Length > 50 ? name[..50] : name;
        int index = 2;
        while (NameExists($"{prefix} ({index})")) index++;
        return $"{prefix} ({index})";
    }

    async void AddClick(object sender, RoutedEventArgs e)
    {
        HideMenus();
        if (await Ask("プロファイルを追加", "", "追加", name: UniqueName("新規プロファイル")) != Answer.Confirm) return;
        await SelectAsync(Slot.Create(Profile.New(NameField.Text.Trim())));
    }

    const string FileFilter = "Micro プロファイル (*.json)|*.json";

    internal async Task ImportAsync(string path)
    {
        var data = ProfileStore.Read(path);
        if (!await CanLeaveAsync()) return;

        var copy = Slot.Create(data with { Name = UniqueName(data.Name) });
        // 保存できるまで現在の下書きを破棄しない。
        store.Save(copy);
        SelectProfile(copy);
        Notify($"「{copy.DisplayName}」をインポートしました");
    }

    async void ImportClick(object sender, RoutedEventArgs e)
    {
        HideMenus();
        try
        {
            var dialog = new OpenFileDialog { Filter = FileFilter, Title = "プロファイルをインポート" };
            if (dialog.ShowDialog(this) == true) await ImportAsync(dialog.FileName);
        }
        catch (Exception ex) { await ErrorAsync(ex.Message); }
    }

    async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (Current.Dirty) return;
        try
        {
            string name = Current.DisplayName;
            var dialog = new SaveFileDialog
            {
                Filter = FileFilter, Title = "プロファイルをエクスポート", DefaultExt = ".json", OverwritePrompt = true,
                FileName = (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "Micro" : name) + ".json"
            };
            if (dialog.ShowDialog(this) != true) return;
            if (string.Equals(Path.GetDirectoryName(dialog.FileName), store.Folder, StringComparison.OrdinalIgnoreCase))
                throw new IOException("保存フォルダーの外に書き出してください。");
            ProfileStore.SaveProfile(dialog.FileName, Current.Original, true);
            Notify("エクスポートしました");
        }
        catch (Exception ex) { await ErrorAsync(ex.Message); }
    }

    async void ReloadClick(object sender, RoutedEventArgs e)
    {
        HideMenus();
        try
        {
            var items = store.Load(profiles.Select(s => s.FileName).ToArray(), Current.FileName);
            if (Current.Dirty && await Ask("保存フォルダーを再読み込みしますか？",
                "未保存の変更を破棄して、保存フォルダー内のプロファイルを反映します。", "再読み込み") != Answer.Confirm) return;
            profiles.Clear();
            profiles.AddRange(items);
            SelectInitial(Current.FileName);
            Persist();
            Notify("保存フォルダーを再読み込みしました");
        }
        catch (Exception ex) { await ErrorAsync(ex.Message); }
    }

    async void BrowseClick(object sender, RoutedEventArgs e)
    {
        HideMenus();
        try
        {
            Directory.CreateDirectory(store.Folder);
            Process.Start(new ProcessStartInfo(store.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) { await ErrorAsync(ex.Message); }
    }

    async void ResetClick(object sender, RoutedEventArgs e)
    {
        if (await Ask("編集中の割り当てを初期値に戻しますか？",
            "保存済みのプロファイルと本体は変更されません。", "初期値に戻す") != Answer.Confirm) return;
        Current.Reset();
        RefreshDraft();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (changingInput) { e.Cancel = true; Notify("接続処理が終わるまでお待ちください"); return; }
        if (allowClose) return;
        if (syncing) { e.Cancel = true; Notify("同期が終わるまでお待ちください"); return; }
        _ = operation?.CancelAsync();
        if (pane == QuestionPane) { e.Cancel = true; ClosePane(); return; }
        if (pane != null) ClosePane();
        if (!Current.Dirty) return;
        e.Cancel = true;
        if (await CanLeaveAsync()) { allowClose = true; Close(); }
    }
}
