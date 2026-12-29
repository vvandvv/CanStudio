using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace CanStudio.Panel
{
    /// <summary>把配置对象转换成 WPF 控件树。</summary>
    public static class PanelBuilder
    {
        private static readonly Brush CardBackground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        private static readonly Brush CardBorder = new SolidColorBrush(Color.FromRgb(0xDD, 0xE3, 0xEA));
        private static readonly Brush HintForeground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));

        private static readonly Brush HoldBackground = new SolidColorBrush(Color.FromRgb(0xEF, 0xF6, 0xFF));
        private static readonly Brush HoldBorder = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));
        private static readonly Brush HoldForeground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));

        private static readonly Brush ToggleOnBackground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
        private static readonly Brush ToggleOnBorder = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
        private static readonly Brush ToggleOnForeground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));

        private static readonly Brush DisabledBackground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));
        private static readonly Brush DisabledBorder = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB));
        private static readonly Brush DisabledForeground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));

        /// <summary>生成面板，返回按钮数量。</summary>
        /// <param name="host">承载面板的容器。</param>
        /// <param name="config">面板配置。</param>
        /// <param name="onPress">按下（hold）或点击（toggle / 旧格式）。</param>
        /// <param name="onRelease">松开（hold）。</param>
        /// <param name="map">可选：记录每个按钮对应的控件，供外部刷新“当前值”显示。</param>
        public static int Build(StackPanel host, PanelConfig config, Action<PanelItem> onPress, Action<PanelItem> onRelease,
            Dictionary<PanelItem, Button> map = null)
        {
            host.Children.Clear();

            if (config == null)
            {
                host.Children.Add(BuildEmptyHint("请点击“载入面板”选择 JSON 文件"));
                return 0;
            }

            int total = config.IsCanvas
                ? BuildCanvas(host, config, onPress, onRelease, map)
                : BuildGroups(host, config, onPress, map);

            if (total == 0)
            {
                host.Children.Add(BuildEmptyHint("面板里没有可用的按钮"));
            }

            return total;
        }

        /// <summary>刷新按钮的当前值显示：值不等于 off_value 时高亮并在文字后带上数值。</summary>
        public static void ShowValue(Button button, PanelItem item, double value)
        {
            if (button == null || item == null) return;

            bool active = Math.Abs(value - item.OffValue) > 1e-9;

            if (item.TargetSignal != null)
            {
                var text = active ? item.Label + " (" + value.ToString("0.###") + ")" : item.Label;
                if (!string.Equals(button.Content as string, text, StringComparison.Ordinal)) button.Content = text;
            }

            button.Background = active ? ToggleOnBackground : HoldBackground;
            button.BorderBrush = active ? ToggleOnBorder : HoldBorder;
            button.Foreground = active ? ToggleOnForeground : HoldForeground;
        }

        public static void ShowMessage(StackPanel host, string message)
        {
            host.Children.Clear();
            host.Children.Add(BuildEmptyHint(message));
        }

        // ---------------- 画布模式（vSpy 风格） ----------------

        private static int BuildCanvas(StackPanel host, PanelConfig config, Action<PanelItem> onPress,
            Action<PanelItem> onRelease, Dictionary<PanelItem, Button> map)
        {
            double maxX = 0;
            double maxY = 0;
            int usable = 0;

            foreach (var item in config.Buttons)
            {
                if (item == null) continue;
                maxX = Math.Max(maxX, item.X + item.W);
                maxY = Math.Max(maxY, item.Y + item.H);
                usable++;
            }

            if (usable == 0) return 0;

            var canvas = new Canvas
            {
                Width = maxX + 12,
                Height = maxY + 12,
                Margin = new Thickness(0, 0, 0, 0)
            };

            if (config.Grid != null && config.Grid.Show) canvas.Background = BuildGridBrush(config.Grid.Step);

            foreach (var item in config.Buttons)
            {
                if (item == null) continue;

                var button = BuildCanvasButton(item, onPress, onRelease);
                if (map != null) map[item] = button;
                Canvas.SetLeft(button, item.X);
                Canvas.SetTop(button, item.Y);
                canvas.Children.Add(button);
            }

            var frame = new Border
            {
                Background = CardBackground,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 12),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = canvas
            };

            if (!string.IsNullOrWhiteSpace(config.Name))
            {
                var title = new TextBlock
                {
                    Text = config.Name,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(2, 0, 0, 8)
                };
                host.Children.Add(title);
            }

            host.Children.Add(frame);
            return usable;
        }

        private static Button BuildCanvasButton(PanelItem item, Action<PanelItem> onPress, Action<PanelItem> onRelease)
        {
            bool resolved = item.IsResolved;

            var button = new Button
            {
                Content = item.Label,
                Width = item.W,
                Height = item.H,
                Padding = new Thickness(6, 0, 6, 0),
                FontSize = 12,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = resolved ? Cursors.Hand : Cursors.No,
                IsEnabled = resolved,
                Tag = item,
                ToolTip = BuildToolTip(item)
            };

            if (!resolved)
            {
                button.Background = DisabledBackground;
                button.BorderBrush = DisabledBorder;
                button.Foreground = DisabledForeground;
                return button;
            }

            if (item.Mode == PanelButtonMode.Toggle)
            {
                ApplyToggleVisual(button, item.ToggleOn);
                button.Click += delegate
                {
                    item.ToggleOn = !item.ToggleOn;
                    ApplyToggleVisual(button, item.ToggleOn);
                    onPress(item);
                };
                return button;
            }

            button.Background = HoldBackground;
            button.BorderBrush = HoldBorder;
            button.Foreground = HoldForeground;

            bool pressed = false;
            long lastDownTicks = 0;

            button.PreviewMouseLeftButtonDown += delegate
            {
                if (pressed) return;
                pressed = true;
                lastDownTicks = Environment.TickCount64;
                onPress(item);
            };

            button.PreviewMouseLeftButtonUp += delegate
            {
                if (!pressed) return;
                pressed = false;
                onRelease(item);
            };

            // 鼠标移出或捕获丢失时也要补发松开帧，避免信号一直保持为 1
            button.LostMouseCapture += delegate
            {
                if (!pressed) return;
                pressed = false;
                onRelease(item);
            };

            // 键盘空格 / 自动化 Invoke 不会产生按下-松开序列，这里补一次“按下即松开”
            button.Click += delegate
            {
                if (Environment.TickCount64 - lastDownTicks < 400) return;
                onPress(item);
                onRelease(item);
            };

            return button;
        }

        private static void ApplyToggleVisual(Button button, bool on)
        {
            button.Background = on ? ToggleOnBackground : HoldBackground;
            button.BorderBrush = on ? ToggleOnBorder : HoldBorder;
            button.Foreground = on ? ToggleOnForeground : HoldForeground;
        }

        private static Brush BuildGridBrush(int step)
        {
            if (step < 4) step = 4;

            var group = new DrawingGroup();
            var lineBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
            lineBrush.Freeze();

            var pen = new Pen(lineBrush, 1);
            pen.Freeze();

            group.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(0, 0), new Point(step, 0))));
            group.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(0, 0), new Point(0, step))));

            var brush = new DrawingBrush(group)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, step, step),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, step, step),
                ViewboxUnits = BrushMappingMode.Absolute
            };
            brush.Freeze();
            return brush;
        }

        private static string BuildToolTip(PanelItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.Note)) return item.Note;

            if (item.TargetSignal != null)
            {
                var builder = new StringBuilder();
                builder.Append(item.TargetSignal.Name).Append(" · ").Append(item.TargetSignal.BitText);
                builder.Append(item.TargetSignal.Order == ByteOrder.Motorola ? " · 大端" : " · 小端");
                builder.Append("\n帧：").Append(item.TargetMessage == null ? item.CanIdText : item.TargetMessage.IdText + " " + item.TargetMessage.Name);
                builder.Append(" · 按住=").Append(item.OnValue.ToString("0.###")).Append(" 松开=").Append(item.OffValue.ToString("0.###"));
                builder.Append("\n按住方式：").Append(item.Mode == PanelButtonMode.Toggle
                    ? "点击翻转，翻转后保持该值"
                    : "按住写入该值并持续发送，满 1s 转长按值，松开回 " + item.OffValue.ToString("0.###"));
                return builder.ToString();
            }

            return DescribeFrame(item);
        }

        // ---------------- 分组模式（旧配置） ----------------

        private static int BuildGroups(StackPanel host, PanelConfig config, Action<PanelItem> onPress,
            Dictionary<PanelItem, Button> map)
        {
            if (!string.IsNullOrWhiteSpace(config.Name))
            {
                host.Children.Add(new TextBlock
                {
                    Text = config.Name,
                    FontSize = 18,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(2, 0, 0, 10)
                });
            }

            int total = 0;

            foreach (var group in config.Groups)
            {
                if (group.Items == null || group.Items.Count == 0) continue;

                var grid = new UniformGrid
                {
                    Columns = Math.Max(1, group.Columns),
                    Margin = new Thickness(0)
                };

                foreach (var item in group.Items)
                {
                    var button = new Button
                    {
                        Content = item.Label,
                        Height = 40,
                        Margin = new Thickness(4),
                        Padding = new Thickness(8, 0, 8, 0),
                        FontSize = 13,
                        HorizontalContentAlignment = HorizontalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Cursor = Cursors.Hand,
                        Tag = item,
                        ToolTip = string.IsNullOrWhiteSpace(item.Note) ? DescribeFrame(item) : item.Note
                    };

                    var captured = item;
                    button.Click += delegate { onPress(captured); };
                    if (map != null) map[captured] = button;
                    grid.Children.Add(button);
                    total++;
                }

                var box = new GroupBox
                {
                    Header = group.Title,
                    Content = grid,
                    Margin = new Thickness(0, 0, 0, 12),
                    Padding = new Thickness(10),
                    Background = CardBackground,
                    BorderBrush = CardBorder
                };

                host.Children.Add(box);
            }

            return total;
        }

        /// <summary>悬停提示中显示的报文摘要。</summary>
        public static string DescribeFrame(PanelItem item)
        {
            var builder = new StringBuilder();
            builder.Append("CH").Append(item.ChannelIndex + 1);
            builder.Append(item.IsExtended ? " · 扩展帧 · 0x" : " · 标准帧 · 0x");
            builder.Append(item.IsExtended ? item.FrameId.ToString("X8") : item.FrameId.ToString("X3"));

            var payload = item.Payload ?? new byte[0];
            builder.Append(" · DLC ").Append(payload.Length);

            if (payload.Length > 0)
            {
                builder.Append(" · ");
                for (int i = 0; i < payload.Length; i++)
                {
                    if (i > 0) builder.Append(' ');
                    builder.Append(payload[i].ToString("X2"));
                }
            }

            return builder.ToString();
        }

        private static TextBlock BuildEmptyHint(string message)
        {
            return new TextBlock
            {
                Text = message,
                Foreground = HintForeground,
                Margin = new Thickness(4, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 22
            };
        }
    }
}
