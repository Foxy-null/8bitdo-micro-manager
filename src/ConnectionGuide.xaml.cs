using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MicroManager;

internal enum GuideAction { Next, Add, Back, SearchAgain }
internal enum Diagram { None, Mode, Home, Pair }

public partial class ConnectionGuide : UserControl
{
    TaskCompletionSource<GuideAction>? response;
    MicroCandidate? selected;
    bool allowBack;
    internal event Action? Canceled;

    public ConnectionGuide() => InitializeComponent();

    static Visibility VisibleIf(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    void Draw(string title, string description, Diagram picture, string? action, string? work,
              string? detail = null, bool add = false, bool settings = false)
    {
        selected = null;
        bool waitingForHeart = picture == Diagram.Home && work != null;
        allowBack = picture == Diagram.Home && !waitingForHeart;
        Candidates.Children.Clear();
        SearchAgain.Visibility = Visibility.Collapsed;
        DeviceScroll.Visibility = Visibility.Collapsed;
        Section.Text = waitingForHeart ? "設定接続" : picture == Diagram.None ? "Micro Manager" : "キーボードのペアリング";
        Step.Text = picture switch { Diagram.Mode => "1 / 3", Diagram.Home when allowBack => "2 / 3", Diagram.Pair => "3 / 3", _ => "" };
        Heading.Text = title;
        Body.Text = description;
        Illustration.Visibility = VisibleIf(picture != Diagram.None);
        Front.Visibility = VisibleIf(picture == Diagram.Home);
        ModeMark.Visibility = VisibleIf(picture == Diagram.Mode);
        PairMark.Visibility = VisibleIf(picture == Diagram.Pair);
        Reason.Text = detail ?? "";
        Technical.IsExpanded = false;
        Technical.Visibility = VisibleIf(!string.IsNullOrWhiteSpace(detail));
        Next.Visibility = VisibleIf(action != null);
        Next.Content = action;
        Next.IsEnabled = true;
        Dismiss.Content = allowBack ? "戻る" : work != null || picture != Diagram.None ? "キャンセル" : "閉じる";
        Working.Visibility = VisibleIf(work != null);
        WorkLabel.Text = work ?? "";
        Activity.IsIndeterminate = work != null && SystemParameters.ClientAreaAnimation;
        More.Visibility = VisibleIf(add || settings);
        AddKeyboard.Visibility = VisibleIf(add);
        Settings.Visibility = VisibleIf(settings);
        Dismiss.Focus();
    }

    internal void Progress(string title, string description, string work, Diagram picture = Diagram.None) =>
        Draw(title, description, picture, null, work);

    internal Task<GuideAction> AskAsync(CancellationToken ct, string title, string description, string action,
        Diagram picture = Diagram.None, string? detail = null, bool add = false, bool settings = false)
    {
        Draw(title, description, picture, action, null, detail, add, settings);
        return WaitAsync(ct);
    }

    async Task<GuideAction> WaitAsync(CancellationToken ct)
    {
        response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await response.Task.WaitAsync(ct); }
        finally { response = null; }
    }

    internal async Task<MicroCandidate?> ChooseAsync(MicroCandidate[] devices, bool keyboard, CancellationToken ct)
    {
        Draw(keyboard ? "追加する Micro を選んでください" : "設定を読み出す Micro を選択",
            keyboard ? "迷ったら、使う 1 台だけ電源を入れて再検索してください。" :
                       "設定用のアドレスはキーボード登録時と異なることがあります。",
            Diagram.None, "この Micro を使う", null);
        Section.Text = keyboard ? "キーボードのペアリング" : "設定接続";
        Dismiss.Content = "キャンセル";
        SearchAgain.Visibility = Visibility.Visible;
        Next.IsEnabled = false;
        DeviceScroll.Visibility = Visibility.Visible;
        foreach (var device in devices)
        {
            string name = keyboard ? WindowsBluetooth.KeyboardName : "Micro（設定用）";
            string label = device.Label(devices) + (device.Paired ? "　登録済み" : "");
            if (device.Address.Length < 4) label += $"（候補 {Candidates.Children.Count + 1}）";
            var nameBlock = new StackPanel();
            nameBlock.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold });
            var info = new TextBlock { Text = label, FontSize = 13, TextWrapping = TextWrapping.Wrap };
            info.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            nameBlock.Children.Add(info);
            var content = new DockPanel { Margin = new Thickness(9, 0, 0, 0) };
            string signal = "";
            if (device.Signal is int rssi)
            {
                var strength = SignalBars(rssi, out signal);
                DockPanel.SetDock(strength, Dock.Right);
                content.Children.Add(strength);
            }
            content.Children.Add(nameBlock);
            var choice = new RadioButton
            {
                Content = content, GroupName = "MicroDevices", Padding = new Thickness(11, 8, 11, 8),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center
            };
            choice.SetResourceReference(ForegroundProperty, "Ink");
            AutomationProperties.SetName(choice, $"{name} {label} {signal}");
            var row = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(12, 2, 4, 2), Child = choice };
            void Highlight(bool active)
            {
                row.SetResourceReference(Border.BorderBrushProperty, active ? "Emphasis" : "Edge");
                row.SetResourceReference(Border.BackgroundProperty, active ? "Tint" : "Surface");
            }
            Highlight(false);
            choice.Checked += (_, _) => { selected = device; Next.IsEnabled = true; Highlight(true); };
            choice.Unchecked += (_, _) => Highlight(false);
            row.MouseLeftButtonDown += (_, _) => { choice.Focus(); choice.IsChecked = true; };
            Candidates.Children.Add(row);
        }
        DeviceScroll.ScrollToHome();
        var action = await WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (action == GuideAction.SearchAgain) return null;
        return selected ?? throw new InvalidOperationException("Micro を選択してください。");
    }

    static StackPanel SignalBars(int rssi, out string signal)
    {
        (signal, int level) = rssi >= -60 ? ("強", 4) : rssi >= -78 ? ("中", 2) : ("弱", 1);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"{rssi} dBm" };
        for (int i = 1; i <= 4; i++)
        {
            var bar = new Border { Width = 3, Height = i * 4, Margin = new Thickness(0, 0, 2, 0),
                CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Bottom };
            bar.SetResourceReference(Border.BackgroundProperty, i <= level ? "Emphasis" : "Edge");
            panel.Children.Add(bar);
        }
        var label = new TextBlock { Text = signal, FontSize = 12, Margin = new Thickness(5, 0, 0, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        panel.Children.Add(label);
        return panel;
    }

    void SearchAgainClick(object sender, RoutedEventArgs e) => response?.TrySetResult(GuideAction.SearchAgain);
    void NextClick(object sender, RoutedEventArgs e) => response?.TrySetResult(GuideAction.Next);
    void AddClick(object sender, RoutedEventArgs e) => response?.TrySetResult(GuideAction.Add);
    void DismissClick(object sender, RoutedEventArgs e)
    {
        if (allowBack) response?.TrySetResult(GuideAction.Back);
        else Canceled?.Invoke();
    }

    void SettingsClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Body.Text = "Windows の設定から「Bluetooth とデバイス」を開いてください。";
            Reason.Text = ex.Message;
            Technical.Visibility = Visibility.Visible;
        }
    }
}
