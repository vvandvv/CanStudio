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

        /// <summary>清空并重新生成面板，返回生成的按钮数量。</summary>
        public static int Build(StackPanel host, PanelConfig config, Action<PanelItem> onClick)
        {
            host.Children.Clear();

            if (config == null)
            {
                host.Children.Add(BuildEmptyHint("请点击“载入配置”选择 JSON 文件"));
                return 0;
            }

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
                    var button = BuildButton(item, onClick);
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

            if (total == 0)
            {
                host.Children.Add(BuildEmptyHint("配置里没有可用的按钮"));
            }

            return total;
        }

        public static void ShowMessage(StackPanel host, string message)
        {
            host.Children.Clear();
            host.Children.Add(BuildEmptyHint(message));
        }

        private static Button BuildButton(PanelItem item, Action<PanelItem> onClick)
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

            button.Click += delegate { onClick(item); };
            return button;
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
