using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MicroManager;

public partial class MainWindow
{
    List<string> order = [];

    internal void BeginOrder(PadButton button)
    {
        target = button;
        order = Current.Draft.Bindings[button.Id].ToList();
        OrderTitle.Text = button.Label + " ボタン・入力順";
        RemoveButton.IsEnabled = order.Count > 0;
        ShowPane(OrderPane);
        DrawKeys();
        CancelOrder.Focus();
    }

    void AcceptOrder(object sender, RoutedEventArgs e) => Assign(order.ToArray());

    void DrawKeys()
    {
        KeyList.Children.Clear();
        for (int i = 0; i < order.Count; i++)
        {
            var (row, body, _) = MakeRow(KeyList, i, (from, to) =>
            {
                Move(order, from, to);
                DrawKeys();
                ((Grid)KeyList.Children[to]).Children[0].Focus();
            });
            row.SetResourceReference(BorderBrushProperty, "Edge");
            body.Children.Add(new TextBlock { Text = (i + 1).ToString(), Width = 22, VerticalAlignment = VerticalAlignment.Center });
            body.Children.Add(Keycap(KeyboardMap.Label(order[i])));
        }
        if (order.Count == 0) KeyList.Children.Add(new TextBlock { Text = "未割当" });
        ApplyOrder.IsEnabled = !order.SequenceEqual(Current.Draft.Bindings[target.Id]);
    }

    void DrawProfiles(int? focus = null)
    {
        ProfileList.Children.Clear();
        for (int i = 0; i < profiles.Count; i++)
        {
            Slot item = profiles[i];
            var (row, body, box) = MakeRow(ProfileList, i, (from, to) =>
            {
                Move(profiles, from, to);
                Persist();
                DrawProfiles(to);
            });
            body.Children.Add(new TextBlock
            {
                Text = item.DisplayName, Width = 151, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (item == Current)
            {
                row.SetResourceReference(BackgroundProperty, "Tint");
                var check = new TextBlock { Text = "✓", FontSize = 17, VerticalAlignment = VerticalAlignment.Center };
                check.SetResourceReference(TextBlock.ForegroundProperty, "Emphasis");
                body.Children.Add(check);
            }
            row.Click += async (_, _) => await SelectAsync(item);
            box.Background = Brushes.Transparent;
            box.ContextMenu = ProfileMenu(item);
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0)
            };
            Button ActionButton(string glyph, string label, string color)
            {
                var icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Symbol"), Margin = new Thickness(0) };
                var button = new Button
                {
                    Width = 33, Height = 33, Content = icon, ToolTip = label, Style = (Style)FindResource("Flat")
                };
                button.SetResourceReference(ForegroundProperty, color);
                AutomationProperties.SetName(button, item.DisplayName + " の" + label);
                actions.Children.Add(button);
                return button;
            }
            ActionButton("\uE70F", "名前を変更", "Ink").Click += async (_, _) => await RenameAsync(item);
            ActionButton("\uE74D", "削除", "Warning").Click += async (_, _) => await DeleteAsync(item);
            box.Children.Add(actions);
            void Reveal()
            {
                bool show = box.IsMouseOver || actions.IsKeyboardFocusWithin;
                actions.Opacity = show ? 1 : 0;
                actions.IsHitTestVisible = show;
            }
            box.MouseEnter += (_, _) => Reveal();
            box.MouseLeave += (_, _) => Reveal();
            actions.IsKeyboardFocusWithinChanged += (_, _) => Reveal();
            Reveal();
        }
        var container = (Grid)ProfileList.Children[focus ?? profiles.IndexOf(Current)];
        var selected = (Button)container.Children[0];
        selected.Focus();
        selected.BringIntoView();
    }

    ContextMenu ProfileMenu(Slot item)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("ProfileMenu"), FontFamily = FontFamily, FontSize = FontSize
        };
        // ポップアップは別のウィンドウで開くため、現在のテーマを共有する。
        menu.Resources.MergedDictionaries.Add(Resources);
        void Add(string title, string glyph, Func<Slot, Task> action, string color = "Ink")
        {
            var command = new MenuItem
            {
                Header = title, Icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Symbol") }
            };
            command.SetResourceReference(ForegroundProperty, color);
            command.Click += async (_, _) =>
            {
                menu.IsOpen = false;
                await action(item);
            };
            menu.Items.Add(command);
        }
        Add("タイトルの編集", "\uE70F", RenameAsync);
        Add("複製", "\uE8C8", DuplicateAsync);
        Add("削除", "\uE74D", DeleteAsync, "Warning");
        return menu;
    }

    static void Move<T>(List<T> list, int from, int to)
    {
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);
    }

    // ドロップまで配列や行の位置は変えず、境界線だけを表示する。
    internal static int DropIndex(int count, double y, double step) =>
        Math.Clamp((int)(y / step), 0, count - 1);

    (Button Row, StackPanel Body, Grid Box) MakeRow(StackPanel list, int index, Action<int, int> move)
    {
        bool profile = list == ProfileList;
        var body = new StackPanel { Orientation = Orientation.Horizontal };
        var grip = new TextBlock { Text = "⠿", Width = 26, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        grip.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        body.Children.Add(grip);
        var button = new Button
        {
            Style = (Style)FindResource("MenuItem"), Content = body, Cursor = Cursors.Hand,
            ToolTip = "ドラッグ または Alt＋↑ / ↓ で並び替え"
        };
        var marker = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
        var box = new Grid { Height = profile ? 45 : 49, Children = { button, marker } };
        button.Margin = new Thickness(0, 2, 0, 2);
        list.Children.Add(box);
        button.PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (Keyboard.Modifiers != ModifierKeys.Alt || key is not (Key.Up or Key.Down)) return;
            e.Handled = true;
            int to = index + (key == Key.Up ? -1 : 1);
            if (to >= 0 && to < list.Children.Count) move(index, to);
        };

        Point start = default;
        bool dragging = false, tracking = false;
        Border? line = null;
        void Clear()
        {
            if (line != null) line.Background = null;
            line = null;
        }
        bool Inside(Point pos) => new Rect(list.RenderSize).Contains(pos) &&
            (!profile || (pos.Y >= ProfileScroll.VerticalOffset &&
                pos.Y < ProfileScroll.VerticalOffset + ProfileScroll.ViewportHeight));
        button.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(list);
            button.Focus();
            tracking = button.CaptureMouse();
            e.Handled = true;
        };
        button.LostMouseCapture += (_, _) => { Clear(); dragging = tracking = false; };
        button.PreviewMouseMove += (_, e) =>
        {
            if (!tracking || e.LeftButton != MouseButtonState.Pressed) return;
            Point p = e.GetPosition(list);
            if (!dragging && (p - start).Length < SystemParameters.MinimumVerticalDragDistance) return;
            dragging = true;
            Clear();
            if (!Inside(p)) return;
            if (profile)
            {
                double y = p.Y - ProfileScroll.VerticalOffset;
                if (y < 12) ProfileScroll.ScrollToVerticalOffset(ProfileScroll.VerticalOffset - 6);
                if (y > ProfileScroll.ViewportHeight - 12) ProfileScroll.ScrollToVerticalOffset(ProfileScroll.VerticalOffset + 6);
            }
            int to = DropIndex(list.Children.Count, p.Y, box.Height);
            if (to == index) return;
            line = (Border)((Grid)list.Children[to]).Children[1];
            line.VerticalAlignment = to > index ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            line.SetResourceReference(Border.BackgroundProperty, "Emphasis");
        };
        button.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!tracking) return;
            e.Handled = true;
            Point p = e.GetPosition(list);
            bool drop = dragging;
            button.ReleaseMouseCapture();
            if (!Inside(p)) return;
            int to = DropIndex(list.Children.Count, p.Y, box.Height);
            if (drop && to != index) move(index, to);
            else if (!drop && profile && new Rect(button.RenderSize).Contains(e.GetPosition(button)))
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        return (button, body, box);
    }
}
