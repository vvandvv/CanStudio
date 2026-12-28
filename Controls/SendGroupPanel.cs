using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace CanStudio.Controls
{
    /// <summary>一条消息发送配置（用于导入/导出 JSON）。</summary>
    public sealed class SendGroupConfig
    {
        public string Id { get; set; } = "";
        public string Data { get; set; } = "";
        public string Mode { get; set; } = "单次";
        public int Count { get; set; } = 1;
        public int Interval { get; set; } = 100;
        public string Dist { get; set; } = "均匀";
        public int UniformMin { get; set; } = 50;
        public int UniformMax { get; set; } = 150;
        public double GaussMean { get; set; } = 100;
        public double GaussVariance { get; set; } = 400;
        public double RayleighSigma { get; set; } = 50;
    }

    /// <summary>
    /// 一个消息配置组：帧ID + 数据 / 模式与参数 / 触发·停止、组号、删除组。
    /// 通道、类型、DLC 由发送面板顶部统一设置。
    /// </summary>
    public sealed class SendGroupPanel : UserControl
    {
        private readonly TextBlock _title = new TextBlock();
        private readonly TextBlock _stat = new TextBlock();
        private readonly Button _remove = new Button();
        private readonly SuggestBox _id = new SuggestBox();
        private readonly SuggestBox _data = new SuggestBox();
        private readonly ComboBox _mode = new ComboBox();
        private readonly ComboBox _dist = new ComboBox();
        private readonly TextBox _loopCount = new TextBox();
        private readonly TextBox _loopInterval = new TextBox();
        private readonly TextBox _uniformMin = new TextBox();
        private readonly TextBox _uniformMax = new TextBox();
        private readonly TextBox _gaussMean = new TextBox();
        private readonly TextBox _gaussVariance = new TextBox();
        private readonly TextBox _rayleighSigma = new TextBox();
        private readonly StackPanel _loopParams = new StackPanel();
        private readonly StackPanel _uniformParams = new StackPanel();
        private readonly StackPanel _gaussParams = new StackPanel();
        private readonly StackPanel _rayleighParams = new StackPanel();
        private readonly Button _run = new Button();
        private readonly DispatcherTimer _timer = new DispatcherTimer();
        private readonly Random _random = new Random();

        private int _index;
        private int _remaining;
        private int _interval = 100;
        private int _uniformLow = 50;
        private int _uniformHigh = 150;
        private double _gaussMeanValue = 100;
        private double _gaussStd = 20;
        private double _rayleighScale = 50;

        private bool _hasRun;
        private bool _runActive;
        private DateTime _runStart;
        private DateTime _runEnd;
        private DateTime _lastSend;

        // 统计：成功次数 / 本次触发以来发送次数
        private int _okCount;
        private int _sentCount;

        /// <summary>请求发送一帧，返回是否成功。</summary>
        public event Func<SendGroupPanel, bool> SendRequested;

        /// <summary>请求删除该组。</summary>
        public event Action<SendGroupPanel> RemoveRequested;

        /// <summary>提示信息。</summary>
        public event Action<string> StatusMessage;

        public SendGroupPanel()
        {
            FontSize = 12;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;

            var card = new Border();
            card.Background = new SolidColorBrush(Color.FromRgb(0xF9, 0xFA, 0xFB));
            card.BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB));
            card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(4);
            card.Padding = new Thickness(8, 7, 8, 7);
            card.Margin = new Thickness(0, 0, 0, 6);

            var body = new StackPanel();
            body.Children.Add(BuildIdRow());
            body.Children.Add(BuildModeRow());
            body.Children.Add(BuildActionRow());
            card.Child = body;

            Content = card;

            _timer.Interval = TimeSpan.FromMilliseconds(100);
            _timer.Tick += (s, e) => Tick();

            ApplyModeVisibility();
        }

        public int Index
        {
            get { return _index; }
        }

        public string IdText
        {
            get { return _id.Text; }
        }

        public string DataText
        {
            get { return _data.Text; }
        }

        public bool IsSending
        {
            get { return _timer.IsEnabled; }
        }

        /// <summary>最近一次发送使用的物理通道（由外部在发送成功后写入）。</summary>
        public uint LastChannel { get; set; }

        public bool HasRun
        {
            get { return _hasRun; }
        }

        public bool RunActive
        {
            get { return _runActive; }
        }

        public DateTime RunStart
        {
            get { return _runStart; }
        }

        public DateTime RunEnd
        {
            get { return _runEnd; }
        }

        public DateTime LastSendTime
        {
            get { return _lastSend; }
        }

        public void SetIndex(int index)
        {
            _index = index;
            _title.Text = "组 " + index;
        }

        public void SetRemovable(bool canRemove)
        {
            _remove.IsEnabled = canRemove;
            _remove.ToolTip = canRemove ? "删除这个发送组" : "至少保留一个发送组";
        }

        public void AddIdHistory(string value)
        {
            _id.AddHistory(value);
        }

        public void AddDataHistory(string value)
        {
            _data.AddHistory(value);
        }

        public void StopSending()
        {
            Stop();
        }

        /// <summary>把界面上的配置导出成可序列化对象。</summary>
        public SendGroupConfig ExportConfig()
        {
            var config = new SendGroupConfig();
            config.Id = _id.Text ?? string.Empty;
            config.Data = _data.Text ?? string.Empty;
            config.Mode = _mode.SelectedItem as string ?? "单次";
            config.Count = ReadInt(_loopCount, 1);
            config.Interval = ReadInt(_loopInterval, 100);
            config.Dist = _dist.SelectedItem as string ?? "均匀";
            config.UniformMin = ReadInt(_uniformMin, 50);
            config.UniformMax = ReadInt(_uniformMax, 150);
            config.GaussMean = ReadDouble(_gaussMean, 100);
            config.GaussVariance = ReadDouble(_gaussVariance, 400);
            config.RayleighSigma = ReadDouble(_rayleighSigma, 50);
            return config;
        }

        /// <summary>用导入的配置覆盖界面。</summary>
        public void ApplyConfig(SendGroupConfig config)
        {
            if (config == null) return;

            _id.Text = config.Id ?? string.Empty;
            _data.Text = config.Data ?? string.Empty;

            _mode.SelectedIndex = NameIndex(_mode, config.Mode, 0);
            _dist.SelectedIndex = NameIndex(_dist, config.Dist, 0);

            _loopCount.Text = config.Count.ToString(CultureInfo.InvariantCulture);
            _loopInterval.Text = config.Interval.ToString(CultureInfo.InvariantCulture);
            _uniformMin.Text = config.UniformMin.ToString(CultureInfo.InvariantCulture);
            _uniformMax.Text = config.UniformMax.ToString(CultureInfo.InvariantCulture);
            _gaussMean.Text = config.GaussMean.ToString("0.###", CultureInfo.InvariantCulture);
            _gaussVariance.Text = config.GaussVariance.ToString("0.###", CultureInfo.InvariantCulture);
            _rayleighSigma.Text = config.RayleighSigma.ToString("0.###", CultureInfo.InvariantCulture);

            ApplyModeVisibility();
        }

        private static int NameIndex(ComboBox box, string name, int fallback)
        {
            if (!string.IsNullOrEmpty(name))
            {
                for (int i = 0; i < box.Items.Count; i++)
                {
                    if (string.Equals(box.Items[i] as string, name, StringComparison.Ordinal)) return i;
                }
            }
            return fallback;
        }

        private static int ReadInt(TextBox box, int fallback)
        {
            int value;
            return int.TryParse((box.Text ?? string.Empty).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        private static double ReadDouble(TextBox box, double fallback)
        {
            double value;
            return double.TryParse((box.Text ?? string.Empty).Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        // ---------------- 界面构建 ----------------

        private static TextBlock Label(string text, double rightMargin)
        {
            var block = new TextBlock();
            block.Text = text;
            block.FontSize = 12;
            block.VerticalAlignment = VerticalAlignment.Center;
            block.Margin = new Thickness(0, 0, rightMargin, 0);
            return block;
        }

        private static void SetupNumber(TextBox box, string text, double width, string tip)
        {
            box.Text = text;
            box.Width = width;
            box.FontSize = 12;
            box.Padding = new Thickness(2, 1, 2, 1);
            box.Margin = new Thickness(0, 0, 8, 0);
            box.VerticalAlignment = VerticalAlignment.Center;
            box.FontFamily = new FontFamily("Consolas");
            box.ToolTip = tip;
        }

        private DockPanel BuildIdRow()
        {
            var row = new DockPanel();
            row.Margin = new Thickness(0, 0, 0, 6);

            var idLabel = Label("帧ID", 6);
            DockPanel.SetDock(idLabel, Dock.Left);
            row.Children.Add(idLabel);

            _id.Height = 24;
            _id.Width = 90;
            _id.FontFamily = new FontFamily("Consolas");
            _id.VerticalAlignment = VerticalAlignment.Center;
            _id.ToolTip = "十六进制 ID，可从收到的帧里选；输入时按 Tab 接受蓝色补全";
            DockPanel.SetDock(_id, Dock.Left);
            row.Children.Add(_id);

            var dataLabel = Label("数据", 6);
            dataLabel.Margin = new Thickness(12, 0, 6, 0);
            DockPanel.SetDock(dataLabel, Dock.Left);
            row.Children.Add(dataLabel);

            _data.Height = 24;
            _data.Width = 200;
            _data.HorizontalAlignment = HorizontalAlignment.Left;
            _data.AutoHex = true;
            _data.FontFamily = new FontFamily("Consolas");
            _data.VerticalAlignment = VerticalAlignment.Center;
            _data.ToolTip = "自动每两位加空格；输入时按 Tab 接受蓝色补全";
            row.Children.Add(_data);

            return row;
        }

        private WrapPanel BuildModeRow()
        {
            var row = new WrapPanel();
            row.Margin = new Thickness(0, 0, 0, 6);

            row.Children.Add(Label("模式", 6));

            _mode.ItemsSource = new[] { "单次", "循环", "随机" };
            _mode.SelectedIndex = 0;
            _mode.Width = 70;
            _mode.FontSize = 12;
            _mode.Margin = new Thickness(0, 0, 10, 0);
            _mode.VerticalAlignment = VerticalAlignment.Center;
            _mode.SelectionChanged += (s, e) => ApplyModeVisibility();
            row.Children.Add(_mode);

            _loopParams.Orientation = Orientation.Horizontal;
            _loopParams.Children.Add(Label("次数", 4));
            SetupNumber(_loopCount, "1", 36, "循环次数，0 表示不限");
            _loopParams.Children.Add(_loopCount);
            _loopParams.Children.Add(Label("间隔", 4));
            SetupNumber(_loopInterval, "100", 46, "两次发送之间的间隔（毫秒，≥10）");
            _loopParams.Children.Add(_loopInterval);
            row.Children.Add(_loopParams);

            _dist.ItemsSource = new[] { "均匀", "高斯", "瑞利" };
            _dist.SelectedIndex = 0;
            _dist.Width = 60;
            _dist.FontSize = 12;
            _dist.Margin = new Thickness(0, 0, 8, 0);
            _dist.VerticalAlignment = VerticalAlignment.Center;
            _dist.SelectionChanged += (s, e) => ApplyModeVisibility();
            row.Children.Add(_dist);

            _uniformParams.Orientation = Orientation.Horizontal;
            _uniformParams.Children.Add(Label("最小", 4));
            SetupNumber(_uniformMin, "50", 34, "最小间隔（毫秒）");
            _uniformParams.Children.Add(_uniformMin);
            _uniformParams.Children.Add(Label("最大", 4));
            SetupNumber(_uniformMax, "150", 34, "最大间隔（毫秒）");
            _uniformParams.Children.Add(_uniformMax);
            row.Children.Add(_uniformParams);

            _gaussParams.Orientation = Orientation.Horizontal;
            _gaussParams.Children.Add(Label("均值", 4));
            SetupNumber(_gaussMean, "100", 34, "高斯分布均值（毫秒）");
            _gaussParams.Children.Add(_gaussMean);
            _gaussParams.Children.Add(Label("方差", 4));
            SetupNumber(_gaussVariance, "400", 34, "高斯分布方差");
            _gaussParams.Children.Add(_gaussVariance);
            row.Children.Add(_gaussParams);

            _rayleighParams.Orientation = Orientation.Horizontal;
            _rayleighParams.Children.Add(Label("尺度", 4));
            SetupNumber(_rayleighSigma, "50", 34, "瑞利分布尺度（毫秒）");
            _rayleighParams.Children.Add(_rayleighSigma);
            row.Children.Add(_rayleighParams);

            return row;
        }

        private DockPanel BuildActionRow()
        {
            var row = new DockPanel();
            row.Margin = new Thickness(0, 2, 0, 0);

            _run.Content = "触发";
            _run.Width = 62;
            _run.Height = 24;
            _run.MinWidth = 0;
            _run.MinHeight = 0;
            _run.Click += Run_Click;
            DockPanel.SetDock(_run, Dock.Left);
            row.Children.Add(_run);

            _stat.Text = "0/0";
            _stat.FontSize = 11;
            _stat.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
            _stat.VerticalAlignment = VerticalAlignment.Center;
            _stat.Margin = new Thickness(8, 0, 0, 0);
            _stat.ToolTip = "成功次数 / 本次触发以来已发送次数";
            DockPanel.SetDock(_stat, Dock.Left);
            row.Children.Add(_stat);

            _remove.Content = "删除组";
            _remove.Width = 62;
            _remove.Height = 24;
            _remove.MinWidth = 0;
            _remove.MinHeight = 0;
            _remove.FontSize = 12;
            _remove.Padding = new Thickness(0);
            _remove.Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));
            _remove.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB));
            _remove.ToolTip = "删除这个发送组";
            _remove.Click += (s, e) =>
            {
                var handler = RemoveRequested;
                if (handler != null) handler(this);
            };
            DockPanel.SetDock(_remove, Dock.Right);
            row.Children.Add(_remove);

            var badge = new Border();
            badge.Background = new SolidColorBrush(Color.FromRgb(0xEF, 0xF6, 0xFF));
            badge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xDB, 0xFE));
            badge.BorderThickness = new Thickness(1);
            badge.CornerRadius = new CornerRadius(4);
            badge.Padding = new Thickness(8, 2, 8, 2);
            badge.HorizontalAlignment = HorizontalAlignment.Center;
            badge.VerticalAlignment = VerticalAlignment.Center;

            _title.Text = "组 0";
            _title.FontSize = 11;
            _title.FontWeight = FontWeights.SemiBold;
            _title.Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
            badge.Child = _title;
            row.Children.Add(badge);

            return row;
        }

        // ---------------- 交互 ----------------

        private void ApplyModeVisibility()
        {
            int mode = _mode.SelectedIndex < 0 ? 0 : _mode.SelectedIndex;
            bool random = mode == 2;
            int kind = _dist.SelectedIndex < 0 ? 0 : _dist.SelectedIndex;

            _loopParams.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
            _dist.Visibility = random ? Visibility.Visible : Visibility.Collapsed;
            _uniformParams.Visibility = random && kind == 0 ? Visibility.Visible : Visibility.Collapsed;
            _gaussParams.Visibility = random && kind == 1 ? Visibility.Visible : Visibility.Collapsed;
            _rayleighParams.Visibility = random && kind == 2 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>一个按钮兼顾触发与停止。</summary>
        private void Run_Click(object sender, RoutedEventArgs e)
        {
            if (_timer.IsEnabled)
            {
                Stop();
                RaiseStatus("已停止发送");
                return;
            }

            string error;
            if (!Prepare(out error))
            {
                RaiseStatus(error);
                return;
            }

            var send = SendRequested;
            if (send == null)
            {
                RaiseStatus("发送通道不可用");
                return;
            }

            _hasRun = true;
            _runStart = DateTime.Now;
            _runActive = true;

            _okCount = 0;
            _sentCount = 0;
            UpdateStat();

            if (_mode.SelectedIndex == 0)
            {
                bool ok = send(this);
                CountResult(ok);
                if (ok) _lastSend = DateTime.Now;
                _runActive = false;
                _runEnd = DateTime.Now;
                RaiseStatus(ok ? "已发送" : "发送失败");
                return;
            }

            _run.Content = "停止";
            _timer.Interval = TimeSpan.FromMilliseconds(NextDelay());
            _timer.Start();
            Tick();
        }

        private void Tick()
        {
            var send = SendRequested;
            if (send == null)
            {
                Stop();
                RaiseStatus("发送通道不可用，已停止");
                return;
            }

            // 单次失败不中断：继续按节奏发，统计里能看出成功率
            bool ok = send(this);
            CountResult(ok);
            if (ok) _lastSend = DateTime.Now;
            else RaiseStatus("第 " + _sentCount + " 次发送失败，继续发送");

            if (_remaining > 0)
            {
                _remaining--;
                if (_remaining <= 0)
                {
                    Stop();
                    RaiseStatus("循环发送完成");
                    return;
                }
            }

            _timer.Interval = TimeSpan.FromMilliseconds(NextDelay());
        }

        private void Stop()
        {
            _timer.Stop();
            _remaining = 0;
            if (_runActive)
            {
                _runActive = false;
                _runEnd = DateTime.Now;
            }
            _run.Content = "触发";
        }

        /// <summary>记录一次发送结果，更新“成功/已发”统计。</summary>
        private void CountResult(bool ok)
        {
            _sentCount++;
            if (ok) _okCount++;
            UpdateStat();
        }

        private void UpdateStat()
        {
            _stat.Text = _okCount + "/" + _sentCount;
            _stat.ToolTip = "成功 " + _okCount + " 次 / 已发送 " + _sentCount + " 次";
        }

        private bool Prepare(out string error)
        {
            error = null;
            int mode = _mode.SelectedIndex < 0 ? 0 : _mode.SelectedIndex;

            if (mode == 1)
            {
                int count;
                if (!TryInt(_loopCount, out count) || count < 0)
                {
                    error = "循环次数必须是非负整数（0 表示不限）";
                    return false;
                }

                int interval;
                if (!TryInt(_loopInterval, out interval) || interval < 10)
                {
                    error = "间隔必须是大于等于 10 的整数（毫秒）";
                    return false;
                }

                _remaining = count;
                _interval = interval;
                return true;
            }

            if (mode == 2)
            {
                int kind = _dist.SelectedIndex < 0 ? 0 : _dist.SelectedIndex;

                if (kind == 0)
                {
                    int low;
                    int high;
                    if (!TryInt(_uniformMin, out low) || !TryInt(_uniformMax, out high))
                    {
                        error = "最小/最大间隔必须是非负整数";
                        return false;
                    }
                    if (high < low)
                    {
                        int swap = low;
                        low = high;
                        high = swap;
                    }
                    _uniformLow = low;
                    _uniformHigh = high;
                    _remaining = 0;
                    return true;
                }

                if (kind == 1)
                {
                    double mean;
                    double variance;
                    if (!TryDouble(_gaussMean, out mean) || !TryDouble(_gaussVariance, out variance))
                    {
                        error = "均值/方差必须是数字";
                        return false;
                    }
                    if (variance < 0)
                    {
                        error = "方差不能为负数";
                        return false;
                    }
                    _gaussMeanValue = mean;
                    _gaussStd = Math.Sqrt(variance);
                    _remaining = 0;
                    return true;
                }

                double scale;
                if (!TryDouble(_rayleighSigma, out scale))
                {
                    error = "尺度必须是数字";
                    return false;
                }
                if (scale <= 0)
                {
                    error = "尺度必须大于 0";
                    return false;
                }
                _rayleighScale = scale;
                _remaining = 0;
                return true;
            }

            _remaining = 0;
            return true;
        }

        private int NextDelay()
        {
            if (_mode.SelectedIndex == 1) return _interval;

            switch (_dist.SelectedIndex)
            {
                case 1:
                    return ClampDelay(_gaussMeanValue + _gaussStd * NextGaussian());
                case 2:
                    return ClampDelay(_rayleighScale * Math.Sqrt(-2.0 * Math.Log(1.0 - _random.NextDouble())));
                default:
                    if (_uniformHigh <= _uniformLow) return Math.Max(10, _uniformLow);
                    return Math.Max(10, _random.Next(_uniformLow, _uniformHigh + 1));
            }
        }

        private static int ClampDelay(double value)
        {
            if (double.IsNaN(value) || value < 10) return 10;
            if (value > 600000) return 600000;
            return (int)Math.Round(value);
        }

        private double NextGaussian()
        {
            double u1 = 1.0 - _random.NextDouble();
            double u2 = _random.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }

        private static bool TryInt(TextBox box, out int value)
        {
            return int.TryParse((box.Text ?? string.Empty).Trim(), out value);
        }

        private static bool TryDouble(TextBox box, out double value)
        {
            return double.TryParse((box.Text ?? string.Empty).Trim(), out value);
        }

        private void RaiseStatus(string message)
        {
            var handler = StatusMessage;
            if (handler != null) handler(message);
        }
    }
}
