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

        private static readonly Brush IdleBackground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        private static readonly Brush IdleBorder = new SolidColorBrush(Color.FromRgb(0xDD, 0xE3, 0xEA));
        private static readonly Brush IdleForeground = new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x37));

        private static readonly Brush SingleOnBackground = new SolidColorBrush(Color.FromRgb(0xE8, 0xF8, 0xEE));
        private static readonly Brush SingleOnBorder = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
        private static readonly Brush SingleOnForeground = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));

        private static readonly Brush CycleOnBackground = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
        private static readonly Brush CycleOnBorder = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
        private static readonly Brush CycleOnForeground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));

        private static readonly Brush DisabledBackground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));
        private static readonly Brush DisabledBorder = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB));
        private static readonly Brush DisabledForeground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));

        /// <summary>生成面板，返回按钮数量。</summary>
        /// <param name="host">承载面板的容器。</param>
        /// <param name="config">面板配置。</param>
        /// <param name="onClick">点击按钮（信号按钮或固定帧按钮）。</param>
        /// <param name="map">可选：记录每个按钮对应的控件，供外部刷新按钮状态。</param>
        /// <param name="onPageChanged">可选：切换分页面板的页签时通知当前页序号。</param>
        public static int Build(StackPanel host, PanelConfig config, Action<PanelItem> onClick,
            Dictionary<PanelItem, Button> map = null, Action<int> onPageChanged = null)
        {
            host.Children.Clear();

            if (config == null)
            {
                host.Children.Add(BuildEmptyHint("请点击“载入面板”选择 JSON 文件"));
                return 0;
            }

            int total = config.HasPages
                ? BuildPages(host, config, onClick, map, onPageChanged)
                : config.IsCanvas
                    ? BuildCanvas(host, config, onClick, map)
                    : BuildGroups(host, config, onClick, map);

            if (total == 0)
            {
                host.Children.Add(BuildEmptyHint("面板里没有可用的按钮"));
            }

            return total;
        }

        /// <summary>按钮的三种显示状态：空闲可点、单次发送中（淡绿）、周期发送中（淡蓝）。</summary>
        public enum PanelButtonState
        {
            Idle,
            SingleRunning,
            CycleRunning
        }

        /// <summary>按发送状态刷新按钮配色；单次发送中禁止再点。</summary>
        public static void ApplyState(Button button, PanelItem item, PanelButtonState state)
        {
            if (button == null || item == null) return;

            button.IsEnabled = state != PanelButtonState.SingleRunning;

            switch (state)
            {
                case PanelButtonState.SingleRunning:
                    button.Background = SingleOnBackground;
                    button.BorderBrush = SingleOnBorder;
                    button.Foreground = SingleOnForeground;
                    break;

                case PanelButtonState.CycleRunning:
                    button.Background = CycleOnBackground;
                    button.BorderBrush = CycleOnBorder;
                    button.Foreground = CycleOnForeground;
                    break;

                default:
                    button.Background = IdleBackground;
                    button.BorderBrush = IdleBorder;
                    button.Foreground = IdleForeground;
                    break;
            }
        }

        public static void ShowMessage(StackPanel host, string message)
        {
            host.Children.Clear();
            host.Children.Add(BuildEmptyHint(message));
        }

        // ---------------- 分页面板（vs3 的多个 Dialog） ----------------

        /// <summary>每个 Dialog 一个页签，页内按绝对坐标排布按钮。</summary>
        private static int BuildPages(StackPanel host, PanelConfig config, Action<PanelItem> onClick,
            Dictionary<PanelItem, Button> map, Action<int> onPageChanged)
        {
            int total = 0;

            var tabs = new TabControl
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };

            if (onPageChanged != null)
            {
                tabs.SelectionChanged += delegate
                {
                    if (tabs.SelectedIndex >= 0) onPageChanged(tabs.SelectedIndex);
                };
            }

            foreach (var page in config.Pages)
            {
                if (page == null || page.Buttons == null || page.Buttons.Count == 0) continue;

                var canvas = BuildCanvasFor(page.Buttons, config.Grid, onClick, map);
                if (canvas == null) continue;

                total += page.Buttons.Count;

                var tab = new TabItem
                {
                    Header = page.Name,
                    Content = new Border
                    {
                        Background = CardBackground,
                        BorderBrush = CardBorder,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(10),
                        Margin = new Thickness(0, 6, 0, 8),
                        Child = canvas
                    }
                };

                tabs.Items.Add(tab);
            }

            if (tabs.Items.Count > 0) host.Children.Add(tabs);

            return total;
        }

        // ---------------- 画布模式（vSpy 风格） ----------------

        private static int BuildCanvas(StackPanel host, PanelConfig config, Action<PanelItem> onClick,
            Dictionary<PanelItem, Button> map)
        {
            var canvas = BuildCanvasFor(config.Buttons, config.Grid, onClick, map);
            if (canvas == null) return 0;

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
            return config.Buttons.Count;
        }

        /// <summary>按绝对坐标生成一块画布；没有按钮时返回 null。</summary>
        private static Canvas BuildCanvasFor(IList<PanelItem> items, PanelGrid grid,
            Action<PanelItem> onClick, Dictionary<PanelItem, Button> map)
        {
            double maxX = 0;
            double maxY = 0;
            int usable = 0;

            foreach (var item in items)
            {
                if (item == null) continue;
                maxX = Math.Max(maxX, item.X + item.W);
                maxY = Math.Max(maxY, item.Y + item.H);
                usable++;
            }

            if (usable == 0) return null;

            var canvas = new Canvas
            {
                Width = maxX + 12,
                Height = maxY + 12,
                Margin = new Thickness(0, 0, 0, 0)
            };

            if (grid != null && grid.Show) canvas.Background = BuildGridBrush(grid.Step);

            foreach (var item in items)
            {
                if (item == null) continue;

                var button = BuildCanvasButton(item, onClick);
                if (map != null) map[item] = button;
                Canvas.SetLeft(button, item.X);
                Canvas.SetTop(button, item.Y);
                canvas.Children.Add(button);
            }

            return canvas;
        }

        private static Button BuildCanvasButton(PanelItem item, Action<PanelItem> onClick)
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

            button.Background = IdleBackground;
            button.BorderBrush = IdleBorder;
            button.Foreground = IdleForeground;

            button.Click += delegate { onClick(item); };

            return button;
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
                builder.Append(" · 按下=").Append(item.OnValue.ToString("0.###")).Append(" 弹起=").Append(item.OffValue.ToString("0.###"));
                builder.Append("\n点击后按工具栏“发送方式”发：单次 = 按周期和次数发完就停；周期发送 = 一直发，再点一次停");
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
