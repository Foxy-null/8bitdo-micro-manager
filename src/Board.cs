using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MicroManager;

public partial class MainWindow
{
    sealed record Row(PadButton Button, Border Box, TextBlock Assignment, TextBlock Label, Button More,
        Ellipse Mark, Path Wire, Path Part);
    readonly List<Row> rows = [];
    int pressedButtons;
    bool pulsing;

    void BuildBoard()
    {
        for (int i = 0; i < Micro.Buttons.Length; i++)
        {
            var b = Micro.Buttons[i];
            bool left = i < 8;
            var wire = new Path { StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round };
            var part = new Path
            {
                Data = Geometry.Parse(b.Outline), StrokeThickness = 5, Fill = Brushes.Transparent,
                Cursor = Cursors.Hand, ToolTip = b.Label, StrokeLineJoin = PenLineJoin.Round
            };
            part.MouseLeftButtonDown += (_, e) => { e.Handled = true; BeginCapture(b); };
            Wires.Children.Add(wire);
            Parts.Children.Add(part);

            var box = new Border
            {
                CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 4, 0, 4),
                BorderThickness = new Thickness(1), MaxHeight = 60
            };
            var dock = new DockPanel();
            box.SetResourceReference(Border.BorderBrushProperty, "Edge");
            var more = new Button
            {
                Content = "⋯", FontSize = 18, Width = 28, MaxHeight = 28, Padding = new Thickness(0),
                Margin = new Thickness(3, 1, 3, 1), Style = (Style)FindResource("Flat"),
                ToolTip = "入力順・割り当てを外す"
            };
            AutomationProperties.SetName(more, b.Label + " の入力順・割り当てを外す");
            more.Click += (_, _) => BeginOrder(b);
            DockPanel.SetDock(more, left ? Dock.Left : Dock.Right);
            dock.Children.Add(more);
            var mapping = new Button
            {
                Style = (Style)FindResource("Flat"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = Cursors.Hand, Padding = new Thickness(0), BorderThickness = new Thickness(0)
            };
            var body = new DockPanel();
            var label = new TextBlock
            {
                Text = b.Label, TextAlignment = TextAlignment.Center, Width = 35,
                VerticalAlignment = VerticalAlignment.Center, FontSize = 16
            };
            DockPanel.SetDock(label, left ? Dock.Right : Dock.Left);
            body.Children.Add(label);
            var assignment = new TextBlock { FontSize = 16 };
            var fit = new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly, Child = assignment,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(2, 0, 2, 0)
            };
            body.Children.Add(fit);
            mapping.Content = body;
            mapping.Click += (_, _) => BeginCapture(b);
            dock.Children.Add(mapping);
            var dot = new Ellipse
            {
                Height = 6, Width = 6, HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(5), IsHitTestVisible = false
            };
            box.Child = new Grid { Children = { dock, dot } };
            (left ? LeftRows : RightRows).Children.Add(box);

            var row = new Row(b, box, assignment, label, more, dot, wire, part);
            rows.Add(row);
            box.MouseEnter += (_, _) => Highlight(row);
            box.MouseLeave += (_, _) => Highlight(row);
            box.IsKeyboardFocusWithinChanged += (_, _) => Highlight(row);
            part.MouseEnter += (_, _) => Highlight(row);
            part.MouseLeave += (_, _) => Highlight(row);
            Highlight(row);
        }
    }

    void ShowPressedButtons(int buttons)
    {
        int changed = buttons ^ pressedButtons;
        pressedButtons = buttons;
        foreach (var row in rows)
            if ((changed & row.Button.Mask) != 0) Highlight(row);
    }

    void Highlight(Row row)
    {
        bool pressed = (pressedButtons & row.Button.Mask) != 0;
        bool hot = pressed || row.Box.IsMouseOver || row.Box.IsKeyboardFocusWithin || row.Part.IsMouseOver;
        row.Box.SetResourceReference(Border.BackgroundProperty, pressed ? "Accent" : hot ? "Tint" : "Surface");
        row.Assignment.SetResourceReference(TextBlock.ForegroundProperty, pressed ? "OnAccent" : "Ink");
        row.Label.SetResourceReference(TextBlock.ForegroundProperty, pressed ? "OnAccent" : "Muted");
        row.More.SetResourceReference(ForegroundProperty, pressed ? "OnAccent" : "Muted");
        row.Mark.SetResourceReference(Shape.FillProperty, pressed ? "OnAccent" : "Emphasis");
        row.Wire.SetResourceReference(Shape.StrokeProperty, hot ? "Emphasis" : "Wire");
        row.Wire.StrokeThickness = pressed ? 2.8 : hot ? 2 : 1.2;
        if (pressed) row.Part.SetResourceReference(Shape.FillProperty, "PressFill");
        else row.Part.Fill = Brushes.Transparent;
        if (hot) row.Part.SetResourceReference(Shape.StrokeProperty, "Emphasis");
        else row.Part.Stroke = null;
    }

    // 画像は縦横比を保ち、左右の行の中心から同じ画像座標まで線を引く。
    void ResizeBoard(object sender, SizeChangedEventArgs e)
    {
        var (width, height) = (Middle.ActualWidth, Middle.ActualHeight);
        double scale = Math.Min(width / 700, height / 440);
        if (scale <= 0) return;
        double x = (width - 700 * scale) / 2, y = (height - 440 * scale) / 2;
        var transform = new MatrixTransform(scale, 0, 0, scale, x, y);
        for (int i = 0; i < rows.Count; i++)
        {
            double start = ((i < 8 ? 0 : width) - x) / scale;
            double top = (height * (i % 8 + .5) / 8 - y) / scale;
            var geometry = Geometry.Parse(FormattableString.Invariant($"M{start} {top}{rows[i].Button.Wire}")).Clone();
            geometry.Transform = transform;
            rows[i].Wire.Data = geometry;
        }
    }

    void RefreshDraft()
    {
        ProfileName.Text = Current.DisplayName;
        foreach (var r in rows)
        {
            string id = r.Button.Id;
            r.Assignment.Text = KeyboardMap.Display(Current.Draft.Bindings[id]);
            r.Mark.Visibility = Current.Changed(id) ? Visibility.Visible : Visibility.Collapsed;
            r.Box.ToolTip = r.Part.ToolTip = r.Button.Label + "  ·  " + r.Assignment.Text;
        }
        RefreshActions();
    }

    void RefreshActions()
    {
        bool online = session != null;
        bool same = !busy && session?.Matches(Current.Draft) == true;
        SyncButton.IsEnabled = online && !busy && !changingInput && !same;
        SyncLabel.Text = syncing ? "同期中" : busy ? "コントローラーを確認中" :
            !online ? paused ? "本体への接続を一時停止中" : "本体を探しています" :
            changingInput ? "接続を確認中" :
            same ? "本体と一致しています" : "本体に同期";
        bool dirty = Current.Dirty;
        SaveButton.IsEnabled = !syncing && dirty;
        ExportButton.IsEnabled = !syncing && !dirty;
        if (dirty == pulsing) return;
        pulsing = dirty;
        Halo.BeginAnimation(OpacityProperty, null);
        Halo.Opacity = dirty ? .6 : 0;
        if (dirty && SystemParameters.ClientAreaAnimation)
        {
            Halo.BeginAnimation(OpacityProperty, new DoubleAnimation(.10, .7, TimeSpan.FromSeconds(.95))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
        }
    }
}
