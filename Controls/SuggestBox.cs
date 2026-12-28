using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CanStudio.Controls
{
    /// <summary>
    /// 带历史候选的输入框：输入时在框内用蓝色字提示补全（Tab 接受），
    /// 右侧小箭头才打开按当前输入前缀过滤、字母序排列的候选列表。
    /// </summary>
    public sealed class SuggestBox : Grid
    {
        private readonly TextBox _input;
        private readonly TextBlock _hint;
        private readonly Border _dropArea;
        private readonly Popup _popup;
        private readonly Border _popupBorder;
        private readonly ListBox _list;
        private readonly List<string> _history = new List<string>();
        private string _suggestion;
        private bool _formatting;

        /// <summary>输入内容变化（含 Tab 补全、选择候选）。</summary>
        public event TextChangedEventHandler TextChanged;

        /// <summary>字体作用到内部输入框与提示文字。</summary>
        public static readonly DependencyProperty FontFamilyProperty =
            DependencyProperty.Register("FontFamily", typeof(FontFamily), typeof(SuggestBox),
                new PropertyMetadata(new FontFamily("Microsoft YaHei UI"), OnFontFamilyChanged));

        public FontFamily FontFamily
        {
            get { return (FontFamily)GetValue(FontFamilyProperty); }
            set { SetValue(FontFamilyProperty, value); }
        }

        /// <summary>是否把输入按两位一组自动加空格（十六进制数据用）。</summary>
        public bool AutoHex { get; set; }

        private static void OnFontFamilyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var box = d as SuggestBox;
            if (box == null) return;

            var font = e.NewValue as FontFamily;
            box._input.FontFamily = font;
            box._hint.FontFamily = font;
            box._list.FontFamily = font;
        }

        public SuggestBox()
        {
            var frame = new Border();
            frame.Background = Brushes.White;
            frame.BorderBrush = new SolidColorBrush(Color.FromRgb(0xAB, 0xAD, 0xB3));
            frame.BorderThickness = new Thickness(1);
            frame.CornerRadius = new CornerRadius(2);
            Children.Add(frame);

            var content = new Grid();
            content.Margin = new Thickness(4, 0, 22, 0);
            frame.Child = content;

            _hint = new TextBlock();
            _hint.VerticalAlignment = VerticalAlignment.Center;
            _hint.IsHitTestVisible = false;
            _hint.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(_hint);

            _input = new TextBox();
            _input.Background = Brushes.Transparent;
            _input.BorderThickness = new Thickness(0);
            _input.Padding = new Thickness(0);
            _input.VerticalAlignment = VerticalAlignment.Center;
            _input.VerticalContentAlignment = VerticalAlignment.Center;
            _input.TextChanged += Input_TextChanged;
            _input.PreviewKeyDown += Input_PreviewKeyDown;
            content.Children.Add(_input);

            // 扁平小箭头，避免系统按钮的立体感
            _dropArea = new Border();
            _dropArea.Width = 18;
            _dropArea.HorizontalAlignment = HorizontalAlignment.Right;
            _dropArea.VerticalAlignment = VerticalAlignment.Stretch;
            _dropArea.Background = Brushes.Transparent;
            _dropArea.Cursor = Cursors.Hand;

            var arrow = new Path();
            arrow.Data = Geometry.Parse("M 0 0 L 8 0 L 4 4.5 Z");
            arrow.Fill = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
            arrow.HorizontalAlignment = HorizontalAlignment.Center;
            arrow.VerticalAlignment = VerticalAlignment.Center;
            _dropArea.Child = arrow;
            _dropArea.MouseLeftButtonUp += (s, e) =>
            {
                ShowList();
                e.Handled = true;
            };
            Children.Add(_dropArea);

            _list = new ListBox();
            _list.BorderThickness = new Thickness(0);
            _list.MaxHeight = 180;
            _list.MouseLeftButtonUp += (s, e) => AcceptSelection();
            _list.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) AcceptSelection();
                else if (e.Key == Key.Escape) _popup.IsOpen = false;
            };

            _popupBorder = new Border();
            _popupBorder.Background = Brushes.White;
            _popupBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0xC7, 0xCB, 0xD1));
            _popupBorder.BorderThickness = new Thickness(1);
            _popupBorder.CornerRadius = new CornerRadius(3);
            _popupBorder.Padding = new Thickness(1);
            _popupBorder.Child = _list;

            _popup = new Popup();
            _popup.PlacementTarget = frame;
            _popup.Placement = PlacementMode.Bottom;
            _popup.StaysOpen = false;
            _popup.AllowsTransparency = true;
            _popup.Child = _popupBorder;
            _popup.Closed += (s, e) => UpdateHint();
            Children.Add(_popup);

            MouseLeftButtonDown += (s, e) =>
            {
                if (!_dropArea.IsMouseOver) _input.Focus();
            };
        }

        public string Text
        {
            get { return _input.Text; }
            set { _input.Text = value ?? string.Empty; }
        }

        /// <summary>加入一条历史候选；已存在则忽略，顺序保持字母序。</summary>
        public void AddHistory(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;

            value = value.Trim();
            if (_history.Contains(value)) return;

            // 下拉打开时不改动列表，避免选项跳动
            if (_popup.IsOpen) return;

            int index = _history.BinarySearch(value, StringComparer.OrdinalIgnoreCase);
            if (index < 0) index = ~index;
            _history.Insert(index, value);

            while (_history.Count > 300) _history.RemoveAt(_history.Count - 1);
        }

        private void Input_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (AutoHex && !_formatting)
            {
                var formatted = FormatHexPairs(_input.Text);
                if (formatted != _input.Text)
                {
                    _formatting = true;
                    _input.Text = formatted;
                    _input.CaretIndex = formatted.Length;
                    _formatting = false;
                }
            }

            UpdateHint();

            var handler = TextChanged;
            if (handler != null) handler(this, e);
        }

        /// <summary>只保留十六进制字符并每两位插一个空格。</summary>
        private static string FormatHexPairs(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var digits = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if ((ch >= '0' && ch <= '9') || (ch >= 'A' && ch <= 'F'))
                {
                    digits.Append(ch);
                }
                else if (ch >= 'a' && ch <= 'f')
                {
                    digits.Append(char.ToUpperInvariant(ch));
                }
            }

            var result = new StringBuilder(digits.Length + digits.Length / 2);
            for (int i = 0; i < digits.Length; i++)
            {
                if (i > 0 && i % 2 == 0) result.Append(' ');
                result.Append(digits[i]);
            }
            return result.ToString();
        }

        /// <summary>按当前输入找回第一条更长的候选，并把后缀画成蓝色提示。</summary>
        private void UpdateHint()
        {
            var typed = _input.Text ?? string.Empty;
            _suggestion = null;

            if (typed.Length > 0 && !_popup.IsOpen)
            {
                foreach (var item in _history)
                {
                    if (item.Length > typed.Length &&
                        item.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                    {
                        _suggestion = item;
                        break;
                    }
                }
            }

            _hint.Inlines.Clear();
            if (_suggestion == null) return;

            _hint.Inlines.Add(new Run(typed) { Foreground = Brushes.Transparent });
            _hint.Inlines.Add(new Run(_suggestion.Substring(typed.Length))
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0x7F, 0xB0, 0xE8))
            });
        }

        private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Tab || _suggestion == null) return;

            var value = _suggestion;
            _input.Text = value;
            _input.CaretIndex = value.Length;
            e.Handled = true;
        }

        private void ShowList()
        {
            if (_history.Count == 0)
            {
                _popup.IsOpen = false;
                return;
            }

            var width = ActualWidth > 0 ? ActualWidth : 160;
            _popupBorder.Width = width;
            _list.ItemsSource = new List<string>(_history);
            _list.SelectedIndex = -1;
            _hint.Inlines.Clear();
            _popup.IsOpen = true;
        }

        private void AcceptSelection()
        {
            var value = _list.SelectedItem as string;
            if (value == null) return;

            _input.Text = value;
            _input.CaretIndex = value.Length;
            _popup.IsOpen = false;
            _input.Focus();
        }
    }
}
