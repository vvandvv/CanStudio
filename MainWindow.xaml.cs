using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CanStudio.Can;
using CanStudio.Controls;
using CanStudio.Devices;
using CanStudio.Panel;
using Microsoft.Win32;

namespace CanStudio
{
    public partial class MainWindow : Window
    {
        private readonly ObservableCollection<CanFrame> _frames = new ObservableCollection<CanFrame>();

        /// <summary>当前实际显示在列表里的帧（过滤后的视图）。</summary>
        private readonly ObservableCollection<CanFrame> _visible = new ObservableCollection<CanFrame>();

        /// <summary>是否钉在最新一条（由“跟随最新”勾选框决定）。</summary>
        private bool FollowLatest
        {
            get { return ChkFollow.IsChecked == true; }
            set { ChkFollow.IsChecked = value; }
        }

        /// <summary>快照：左键点击某条后，以它为中心上下各 10 条，显示在下方分屏窗口。</summary>
        private readonly ObservableCollection<CanFrame> _snap = new ObservableCollection<CanFrame>();

        /// <summary>暂停时显示的那份 buffer 拷贝；恢复时丢弃。</summary>
        private readonly ObservableCollection<CanFrame> _frozen = new ObservableCollection<CanFrame>();
        private readonly ConcurrentQueue<CanFrame> _incoming = new ConcurrentQueue<CanFrame>();

        private CanDevice _device;
        private UdsClient _uds;
        private DispatcherTimer _flushTimer;
        private string _panelPath;

        // ---- 控制面板（vSpy 风格） ----
        private PanelConfig _panelConfig;
        private string _signalPath;
        private SignalDatabase _signalDb;

        /// <summary>每个报文 ID 一份 8 字节影子数据，多个按钮改同一帧的不同位时互不覆盖。</summary>
        private readonly Dictionary<uint, byte[]> _panelShadow = new Dictionary<uint, byte[]>();

        /// <summary>面板用到的报文（周期发送时逐个按报文周期发）。</summary>
        private readonly List<MessageDef> _panelMessages = new List<MessageDef>();
        private readonly Dictionary<uint, long> _panelNextDue = new Dictionary<uint, long>();
        private DispatcherTimer _panelCycleTimer;

        /// <summary>正在按住的按钮：按下时刻 + 是否已经切到“长按”值。</summary>
        private readonly Dictionary<PanelItem, PanelHold> _panelHolds = new Dictionary<PanelItem, PanelHold>();

        /// <summary>按钮控件索引，用来把“当前值”显示回按钮上。</summary>
        private readonly Dictionary<PanelItem, Button> _panelButtons = new Dictionary<PanelItem, Button>();

        /// <summary>协议里的长按阈值：按住满 1s 由短按值 1 切成长按值 2。</summary>
        private const int PanelLongPressMs = 1000;

        /// <summary>每个报文本轮还剩几帧要发（“次数”限制用；不在表里表示不限）。</summary>
        private readonly Dictionary<uint, int> _panelRemain = new Dictionary<uint, int>();

        /// <summary>手动点了“停止”后暂停周期帧，下次按键或点“开始”恢复。</summary>
        private bool _panelCycleStopped;

        private sealed class PanelHold
        {
            public long DownTicks;
            public bool LongSent;
        }

        // ---- CSV 录制回放 ----
        private readonly List<PlaybackItem> _playbackItems = new List<PlaybackItem>();
        private long[] _playbackCum = new long[0];
        private string _playbackPath;
        private int _playbackIndex;
        private bool _playbackRunning;
        private bool _playbackPaused;
        private long _playbackElapsedMs;
        private DispatcherTimer _playbackTimer;
        private System.Diagnostics.Stopwatch _playbackWatch;

        /// <summary>切换页签时用于临时屏蔽 SelectionChanged 的递归。</summary>
        private bool _tabSyncing;

        // ---- 手动发送录制 ----
        private SendRecorder _sendRecorder;

        private IdFilter _rxIdFilter;
        private IdFilter _watchFilter;
        private bool _rxFilterEnabled;
        private int _rxChannelFilter = -1;
        private string _rxDirFilter;
        private bool _paused;
        private int _maxRows = 500;

        // ---- 接收列表显示模式（Tracer：全部 / 合并同 ID / 只显示变化） ----
        private const int TraceModeAll = 0;
        private const int TraceModeMerge = 1;
        private const int TraceModeChanged = 2;

        /// <summary>合并显示：每个 方向+通道+ID 对应一行。</summary>
        private readonly Dictionary<string, CanFrame> _traceRows = new Dictionary<string, CanFrame>();

        /// <summary>只显示变化：每个 方向+通道+ID 上一次的数据。</summary>
        private readonly Dictionary<string, string> _traceLastData = new Dictionary<string, string>();

        // ---- 总线负载 / 帧速率（1 秒滑动窗口） ----
        private sealed class BusStat
        {
            public readonly Queue<long> Ticks = new Queue<long>();
            public readonly Queue<int> Bits = new Queue<int>();
            public double PeakLoad;
        }

        private readonly Dictionary<uint, BusStat> _busStats = new Dictionary<uint, BusStat>();

        private readonly List<SendGroupPanel> _sendGroups = new List<SendGroupPanel>();
        private readonly List<ExpectRow> _expectRows = new List<ExpectRow>();

        /// <summary>收到的原始帧（按时间顺序），供预期回复按时间窗回查。</summary>
        private readonly List<CanFrame> _rxBuffer = new List<CanFrame>();
        private const int RxBufferCap = 30000;
        private DateTime _rxEvictedThrough = DateTime.MinValue;
        private DispatcherTimer _expectTimer;

        private readonly List<string> _idHistory = new List<string>();
        private readonly HashSet<string> _idHistorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _dataHistory = new List<string>();
        private readonly HashSet<string> _dataHistorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private DeviceProfile _profile;
        private readonly List<ChannelBinding> _channelBindings = new List<ChannelBinding>();
        private readonly List<uint> _activeChannels = new List<uint>();
        private bool _attached;

        /// <summary>通道下拉项，保存显示文字与真实通道索引。</summary>
        private sealed class ChannelOption
        {
            public string Text { get; private set; }
            public uint Index { get; private set; }

            public ChannelOption(string text, uint index)
            {
                Text = text;
                Index = index;
            }

            public override string ToString()
            {
                return Text;
            }
        }

        /// <summary>设备栏中某个通道的编辑控件。</summary>
        private sealed class ChannelBinding
        {
            public ChannelProfile Profile;
            public ComboBox BaudBox;
            public ComboBox ModeBox;
        }

        /// <summary>一条预期回复：预期 ID + 对应组 + 检查时间窗 + 结果色块。</summary>
        private sealed class ExpectRow
        {
            public SendGroupPanel Target;
            public ComboBox TargetBox;
            public ComboBox WindowBox;
            public SuggestBox IdBox;
            public Border ResultBlock;
            public Grid Root;
            public DateTime LastCardRun = DateTime.MinValue;
            public uint LastCardId;
        }

        /// <summary>面板状态文件（panel_state.json）：每个报文一份 8 字节当前数据。</summary>
        private sealed class PanelStateFile
        {
            public string SavedAt { get; set; }
            public string Panel { get; set; }
            public List<PanelStateFrame> Frames { get; set; } = new List<PanelStateFrame>();
        }

        private sealed class PanelStateFrame
        {
            public string Id { get; set; }
            public string Data { get; set; }
        }

        private static readonly JsonSerializerOptions JsonIndented = new JsonSerializerOptions { WriteIndented = true };

        /// <summary>面板状态文件路径（与 exe 同目录）。</summary>
        private static string PanelStatePath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "panel_state.json"); }
        }

        /// <summary>responseTo 下拉项。</summary>
        private sealed class GroupOption
        {
            public SendGroupPanel Group;

            public override string ToString()
            {
                return "组 " + Group.Index;
            }
        }

        /// <summary>发送配置文件（trans_config.*.json）。</summary>
        private sealed class SendConfigFile
        {
            public int Channel { get; set; }
            public int Type { get; set; } = 1;
            public int Dlc { get; set; } = 8;
            public List<SendGroupConfig> Groups { get; set; } = new List<SendGroupConfig>();
            public List<ExpectConfig> Expectations { get; set; } = new List<ExpectConfig>();
        }

        private sealed class ExpectConfig
        {
            public string Id { get; set; } = "";
            public int Group { get; set; }
            public int Window { get; set; } = 500;
        }

        private long _rxCount;
        private long _txCount;

        /// <summary>按通道分组统计（键为 0 基通道号）。</summary>
        private readonly Dictionary<uint, long> _rxByChannel = new Dictionary<uint, long>();
        private readonly Dictionary<uint, long> _txByChannel = new Dictionary<uint, long>();

        public MainWindow()
        {
            InitializeComponent();

            RxGrid.ItemsSource = _visible;
            SnapGrid.ItemsSource = _snap;
            SnapPanel.MouseRightButtonUp += SnapPanel_MouseRightButtonUp;
            RxGrid.PreviewMouseWheel += RxGrid_PreviewMouseWheel;
            RxGrid.PreviewMouseLeftButtonDown += RxGrid_PreviewMouseLeftButtonDown;
            RxGrid.PreviewMouseRightButtonUp += RxGrid_PreviewMouseRightButtonUp;

            _flushTimer = new DispatcherTimer();
            _flushTimer.Interval = TimeSpan.FromMilliseconds(60);
            _flushTimer.Tick += FlushTimer_Tick;
            _flushTimer.Start();

            ScanDevices();

            AddSendGroup();
            RefreshChannelCombos();

            _expectTimer = new DispatcherTimer();
            _expectTimer.Interval = TimeSpan.FromMilliseconds(100);
            _expectTimer.Tick += (s, e) => EvaluateExpectations();
            _expectTimer.Start();

            Closing += MainWindow_Closing;
        }

        // ---------------- 设备 ----------------

        private void BtnRescan_Click(object sender, RoutedEventArgs e)
        {
            ScanDevices();
        }

        /// <summary>枚举系统中现有的设备，填充下拉列表。</summary>
        private void ScanDevices()
        {
            List<DiscoveredDevice> devices;
            try
            {
                devices = DeviceLocator.Discover();
            }
            catch (Exception ex)
            {
                Status("枚举设备失败：" + ex.Message);
                return;
            }

            CmbDevice.ItemsSource = devices;

            if (devices.Count == 0)
            {
                _profile = null;
                CmbDevice.SelectedIndex = -1;
                ChannelHost.Children.Clear();
                _channelBindings.Clear();
                TxtDeviceFile.Text = string.Empty;
                BtnAttach.IsEnabled = false;
                Status("没有检测到 CAN 设备：请检查 USB 连接与驱动，然后点“重新扫描”");
                return;
            }

            BtnAttach.IsEnabled = true;
            CmbDevice.SelectedIndex = 0;
            Status("检测到 " + devices.Count + " 个设备");
        }

        private void CmbDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_attached) return;

            var device = CmbDevice.SelectedItem as DiscoveredDevice;
            if (device == null)
            {
                _profile = null;
                ChannelHost.Children.Clear();
                _channelBindings.Clear();
                TxtDeviceFile.Text = string.Empty;
                return;
            }

            // 见过就载入 设备名.json，没见过就生成默认配置
            _profile = DeviceProfileStore.LoadOrCreate(device.Name, device.Type, device.Index, device.ChannelCount);
            BuildChannelEditors(_profile);
            Status("已载入设备配置：" + Path.GetFileName(DeviceProfileStore.PathFor(_profile.Name)));
        }

        /// <summary>根据设备配置动态生成通道编辑控件。</summary>
        private void BuildChannelEditors(DeviceProfile profile)
        {
            ChannelHost.Children.Clear();
            _channelBindings.Clear();

            if (profile == null) return;

            foreach (var channel in profile.Channels)
            {
                var row = new StackPanel();
                row.Orientation = Orientation.Horizontal;
                row.Margin = new Thickness(0, 0, 18, 6);

                var label = new TextBlock();
                label.Text = "CH" + channel.Index;
                label.VerticalAlignment = VerticalAlignment.Center;
                label.Margin = new Thickness(0, 0, 6, 0);

                var baudBox = new ComboBox();
                baudBox.Width = 108;
                baudBox.ItemsSource = CanCatalog.BaudRates;
                baudBox.SelectedItem = CanCatalog.FindBaudRate(channel.Bitrate) ?? CanCatalog.BaudRates[2];

                var modeLabel = new TextBlock();
                modeLabel.Text = "模式";
                modeLabel.VerticalAlignment = VerticalAlignment.Center;
                modeLabel.Margin = new Thickness(10, 0, 6, 0);

                var modeBox = new ComboBox();
                modeBox.Width = 156;
                modeBox.ItemsSource = new[] { "正常模式", "监听模式（只接收）" };
                modeBox.SelectedIndex = channel.IsListenOnly ? 1 : 0;

                row.Children.Add(label);
                row.Children.Add(baudBox);
                row.Children.Add(modeLabel);
                row.Children.Add(modeBox);
                ChannelHost.Children.Add(row);

                var binding = new ChannelBinding();
                binding.Profile = channel;
                binding.BaudBox = baudBox;
                binding.ModeBox = modeBox;
                _channelBindings.Add(binding);
            }

            TxtDeviceFile.Text = DeviceProfileStore.PathFor(profile.Name);

            if (!_attached) RefreshChannelCombos();
        }

        /// <summary>把界面上的选择写回配置对象。</summary>
        private void ApplyUiToProfile()
        {
            foreach (var binding in _channelBindings)
            {
                var baud = binding.BaudBox.SelectedItem as BaudRateItem;
                if (baud != null) binding.Profile.Bitrate = baud.Name;
                binding.Profile.Mode = binding.ModeBox.SelectedIndex == 1 ? "listen" : "normal";
            }
        }

        private void BtnAttach_Click(object sender, RoutedEventArgs e)
        {
            if (_attached) return;

            var item = CmbDevice.SelectedItem as DiscoveredDevice;
            if (item == null || _profile == null)
            {
                Status("请先选择一个设备");
                return;
            }

            ApplyUiToProfile();

            var enabled = new List<ChannelProfile>();
            foreach (var channel in _profile.Channels)
            {
                if (channel.Enabled) enabled.Add(channel);
            }
            if (enabled.Count == 0)
            {
                Status("设备配置里没有启用任何通道");
                return;
            }

            var device = new CanDevice(item.Type, item.Index);
            bool opened;
            try
            {
                opened = device.Open();
            }
            catch (DllNotFoundException)
            {
                Status("找不到 ControlCAN.dll：请把 32 位 DLL 放到 CanStudio.exe 同目录");
                return;
            }
            catch (BadImageFormatException)
            {
                Status("ControlCAN.dll 位数不匹配：本程序是 x86，必须使用 32 位 DLL");
                return;
            }

            if (!opened)
            {
                device.Dispose();
                Status("VCI_OpenDevice 失败：" + item.Name + " 可能被其它程序占用");
                return;
            }

            var started = new List<uint>();
            foreach (var channel in enabled)
            {
                var baud = CanCatalog.FindBaudRate(channel.Bitrate) ?? CanCatalog.BaudRates[2];

                byte filter = 0;
                uint accCode = 0;
                uint accMask = 0xFFFFFFFF;
                if (channel.FilterEnabled)
                {
                    TryParseHexUInt(channel.AccCode, out accCode);
                    TryParseHexUInt(channel.AccMask, out accMask);
                    filter = 1;
                }

                uint index = (uint)(channel.Index - 1);
                var canChannel = device.InitChannel(index, baud.Timing0, baud.Timing1,
                    filter, accCode, accMask, (byte)(channel.IsListenOnly ? 1 : 0));
                if (canChannel == null) continue;
                if (!device.StartChannel(index)) continue;

                canChannel.Received += OnFrameReceived;
                canChannel.Start();
                started.Add(index);
            }

            if (started.Count == 0)
            {
                device.Dispose();
                Status("通道初始化或启动失败：请检查波特率与接线");
                return;
            }

            _device = device;
            _uds = null;
            _attached = true;

            _activeChannels.Clear();
            _activeChannels.AddRange(started);

            // 记录本次选择的连接参数
            DeviceProfileStore.Save(_profile);

            BtnAttach.IsEnabled = false;
            BtnDetach.IsEnabled = true;
            BtnRescan.IsEnabled = false;
            CmbDevice.IsEnabled = false;
            SetChannelEditorsEnabled(false);
            RefreshChannelCombos();

            var names = new List<string>();
            foreach (var index in started) names.Add("CH" + (index + 1));

            Status(string.Format("已连接 {0}，通道 {1}（配置：{2}）",
                _profile.Name, string.Join("、", names.ToArray()),
                Path.GetFileName(DeviceProfileStore.PathFor(_profile.Name))));
        }

        private void BtnDetach_Click(object sender, RoutedEventArgs e)
        {
            Detach();
        }

        private void Detach()
        {
            foreach (var group in _sendGroups) group.StopSending();

            var device = _device;
            _device = null;
            _uds = null;

            if (device != null)
            {
                device.Dispose();
            }

            _attached = false;
            _activeChannels.Clear();

            BtnAttach.IsEnabled = CmbDevice.SelectedItem != null;
            BtnDetach.IsEnabled = false;
            BtnRescan.IsEnabled = true;
            CmbDevice.IsEnabled = true;
            SetChannelEditorsEnabled(true);
            RefreshChannelCombos();
            Status("设备已断开");
        }

        private void SetChannelEditorsEnabled(bool enabled)
        {
            foreach (var binding in _channelBindings)
            {
                binding.BaudBox.IsEnabled = enabled;
                binding.ModeBox.IsEnabled = enabled;
            }
        }

        /// <summary>按当前设备/通道配置刷新发送与 UDS 的通道下拉。</summary>
        private void RefreshChannelCombos()
        {
            var options = new List<ChannelOption>();

            if (_attached)
            {
                foreach (var index in _activeChannels)
                {
                    options.Add(new ChannelOption("CH" + (index + 1), index));
                }
            }
            else if (_profile != null)
            {
                foreach (var channel in _profile.Channels)
                {
                    if (channel.Enabled) options.Add(new ChannelOption("CH" + channel.Index, (uint)(channel.Index - 1)));
                }
            }

            uint current = SelectedChannelIndex(CmbTxChannel);

            CmbTxChannel.ItemsSource = options;
            int pick = 0;
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i].Index == current)
                {
                    pick = i;
                    break;
                }
            }
            if (options.Count > 0) CmbTxChannel.SelectedIndex = pick;

            CmbUdsChannel.ItemsSource = options;
            if (options.Count > 0) CmbUdsChannel.SelectedIndex = 0;
        }

        private uint SelectedChannelIndex(ComboBox box)
        {
            var option = box.SelectedItem as ChannelOption;
            return option == null ? 0 : option.Index;
        }

        private void OnFrameReceived(CanFrame frame)
        {
            _incoming.Enqueue(frame);

            var uds = _uds;
            if (uds != null) uds.OnRx(frame);
        }

        // ---------------- 刷新界面 ----------------

        /// <summary>正在把滚动位置同步给覆盖式滚动条（避免回环）。</summary>
        private bool _txScrollSyncing;

        /// <summary>手动触发页滚动时，把手动滚动的滚动条位置/范围同步过去。</summary>
        private void TxScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (TxScroll == null || TxScrollBar == null) return;

            _txScrollSyncing = true;
            try
            {
                TxScrollBar.Maximum = Math.Max(0, TxScroll.ScrollableHeight);
                TxScrollBar.ViewportSize = TxScroll.ViewportHeight;
                TxScrollBar.LargeChange = Math.Max(20, TxScroll.ViewportHeight * 0.9);
                TxScrollBar.Value = TxScroll.VerticalOffset;
                TxScrollBar.Visibility = TxScroll.ScrollableHeight > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _txScrollSyncing = false;
            }
        }

        private void TxScrollBar_Scroll(object sender, ScrollEventArgs e)
        {
            if (_txScrollSyncing || TxScroll == null) return;

            switch (e.ScrollEventType)
            {
                case ScrollEventType.SmallIncrement:
                    TxScroll.ScrollToVerticalOffset(TxScroll.VerticalOffset + 24);
                    break;
                case ScrollEventType.SmallDecrement:
                    TxScroll.ScrollToVerticalOffset(TxScroll.VerticalOffset - 24);
                    break;
                case ScrollEventType.LargeIncrement:
                    TxScroll.ScrollToVerticalOffset(TxScroll.VerticalOffset + TxScroll.ViewportHeight * 0.9);
                    break;
                case ScrollEventType.LargeDecrement:
                    TxScroll.ScrollToVerticalOffset(TxScroll.VerticalOffset - TxScroll.ViewportHeight * 0.9);
                    break;
                case ScrollEventType.First:
                    TxScroll.ScrollToTop();
                    break;
                case ScrollEventType.Last:
                    TxScroll.ScrollToBottom();
                    break;
                default:
                    TxScroll.ScrollToVerticalOffset(e.NewValue);
                    break;
            }
        }

        private void FlushTimer_Tick(object sender, EventArgs e)
        {
            int drained = 0;
            int displayed = 0;
            const int displayBudget = 120;
            CanFrame frame;

            HashSet<string> newIds = new HashSet<string>();
            HashSet<string> newData = new HashSet<string>();

            while (drained < 1500 && _incoming.TryDequeue(out frame))
            {
                drained++;

                if (frame.Dir == "RX")
                {
                    _rxCount++;
                    CountChannel(_rxByChannel, frame.Channel);
                    RecordBus(frame);
                    newIds.Add(frame.IdText);
                    if (frame.Data != null && frame.Data.Length > 0) newData.Add(frame.DataText);

                    _rxBuffer.Add(frame);
                    if (_rxBuffer.Count > RxBufferCap)
                    {
                        var evicted = _rxBuffer[0].Time;
                        if (evicted > _rxEvictedThrough) _rxEvictedThrough = evicted;
                        _rxBuffer.RemoveRange(0, _rxBuffer.Count - RxBufferCap);
                    }

                    var watch = _watchFilter;
                    if (watch != null && watch.IsMatch(frame)) ShowWatchBubble(frame);
                }

                if (displayed >= displayBudget) continue;

                _frames.Add(frame);
                if (PassesFilter(frame)) AppendVisible(frame);
                displayed++;
            }

            RememberHistory(newIds, _idHistory, _idHistorySet);
            RememberHistory(newData, _dataHistory, _dataHistorySet);

            foreach (var value in newIds)
            {
                foreach (var group in _sendGroups) group.AddIdHistory(value);
                foreach (var row in _expectRows) row.IdBox.AddHistory(value);
            }
            foreach (var value in newData)
            {
                foreach (var group in _sendGroups) group.AddDataHistory(value);
            }

            if (_frames.Count > _maxRows)
            {
                int remove = _frames.Count - _maxRows;
                for (int i = 0; i < remove; i++) _frames.RemoveAt(0);
            }

            int removedVisible = 0;
            while (_visible.Count > _maxRows)
            {
                _visible.RemoveAt(0);
                removedVisible++;
            }

            if (!_paused && removedVisible > 0 && ChkFollow.IsChecked != true)
            {
                // 取消“跟随最新”后视图停在原处：被挤掉的只是更老的记录，按删除条数补偿滚动位置
                var scroll = FindScrollViewer(RxGrid);
                if (scroll != null)
                {
                    double step = scroll.CanContentScroll ? 1.0 : Math.Max(1.0, RxGrid.RowHeight);
                    scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset - removedVisible * step));
                }
            }

            if (!_paused && displayed > 0 && ChkFollow.IsChecked == true && _visible.Count > 0)
            {
                RxGrid.ScrollIntoView(_visible[_visible.Count - 1]);
            }

            TxtRows.Text = (_paused ? _frozen.Count : _visible.Count) + " / " + _frames.Count + " 条";
            UpdateCounters();
            UpdateBusLoad();
        }

        private static void CountChannel(Dictionary<uint, long> counters, uint channel)
        {
            long value;
            counters.TryGetValue(channel, out value);
            counters[channel] = value + 1;
        }

        /// <summary>状态栏计数器：按通道分组显示 RX/TX，后面再给合计。</summary>
        private void UpdateCounters()
        {
            int channels = _profile != null && _profile.Channels.Count > 0 ? _profile.Channels.Count : 2;
            if (channels < 2) channels = 2;

            var builder = new StringBuilder();
            for (int i = 0; i < channels; i++)
            {
                long rx;
                long tx;
                _rxByChannel.TryGetValue((uint)i, out rx);
                _txByChannel.TryGetValue((uint)i, out tx);

                if (builder.Length > 0) builder.Append("   |   ");
                builder.Append("CH").Append(i + 1)
                       .Append("  RX ").Append(rx.ToString("N0"))
                       .Append("  TX ").Append(tx.ToString("N0"));
            }

            TxtCounters.Text = builder.ToString();
        }

        /// <summary>把一帧的位数记进该通道的 1 秒滑窗，用于算帧速率和总线负载。</summary>
        private void RecordBus(CanFrame frame)
        {
            if (frame == null) return;

            BusStat stat;
            if (!_busStats.TryGetValue(frame.Channel, out stat))
            {
                stat = new BusStat();
                _busStats[frame.Channel] = stat;
            }

            stat.Ticks.Enqueue(Environment.TickCount64);
            stat.Bits.Enqueue(FrameBits(frame));
        }

        /// <summary>一帧在总线上占的位数（标准帧 47 位、扩展帧 67 位开销，未计位填充）。</summary>
        private static int FrameBits(CanFrame frame)
        {
            int overhead = frame.Extended ? 67 : 47;
            return frame.Remote ? overhead : overhead + 8 * Math.Min(frame.Dlc, 8);
        }

        /// <summary>该通道的波特率（kbps），从设备配置里读。</summary>
        private int ChannelBitrateKbps(uint channel)
        {
            var profile = _profile;
            if (profile == null || profile.Channels == null) return 500;

            int index = (int)channel;
            if (index < 0 || index >= profile.Channels.Count) return 500;

            var text = profile.Channels[index].Bitrate ?? string.Empty;
            var digits = new string(text.TakeWhile(char.IsDigit).ToArray());
            int value;
            if (int.TryParse(digits, out value) && value > 0) return value;
            return 500;
        }

        /// <summary>状态栏总线信息：每通道帧速率、当前负载和峰值负载。</summary>
        private void UpdateBusLoad()
        {
            int channels = _profile != null && _profile.Channels.Count > 0 ? _profile.Channels.Count : 2;
            if (channels < 2) channels = 2;

            long now = Environment.TickCount64;
            var builder = new StringBuilder();
            double maxLoad = 0;

            for (int i = 0; i < channels; i++)
            {
                BusStat stat;
                if (!_busStats.TryGetValue((uint)i, out stat))
                {
                    stat = new BusStat();
                    _busStats[(uint)i] = stat;
                }

                while (stat.Ticks.Count > 0 && now - stat.Ticks.Peek() > 1000)
                {
                    stat.Ticks.Dequeue();
                    stat.Bits.Dequeue();
                }

                long bits = 0;
                foreach (var value in stat.Bits) bits += value;

                int kbps = ChannelBitrateKbps((uint)i);
                double load = kbps > 0 ? bits / (kbps * 1000.0) * 100.0 : 0;
                if (load > stat.PeakLoad) stat.PeakLoad = load;
                if (load > maxLoad) maxLoad = load;

                if (builder.Length > 0) builder.Append("   |   ");
                builder.Append("CH").Append(i + 1)
                       .Append("  ").Append(stat.Ticks.Count).Append("帧/秒")
                       .Append("  ").Append(load.ToString("0.0")).Append("%")
                       .Append("(峰").Append(stat.PeakLoad.ToString("0.0")).Append("%)");
            }

            if (TxtBusLoad != null)
            {
                TxtBusLoad.Text = builder.ToString();
                TxtBusLoad.Foreground = maxLoad >= 70 ? BusLoadDangerBrush
                    : maxLoad >= 40 ? BusLoadWarnBrush : BusLoadNormalBrush;
            }
        }

        private static readonly Brush BusLoadNormalBrush = FrozenBrush(Color.FromRgb(0x37, 0x41, 0x51));
        private static readonly Brush BusLoadWarnBrush = FrozenBrush(Color.FromRgb(0xB4, 0x53, 0x09));
        private static readonly Brush BusLoadDangerBrush = FrozenBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));

        private static Brush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>一条帧是否通过当前的通道 / 方向 / ID 过滤。</summary>
        private bool PassesFilter(CanFrame frame)
        {
            if (frame == null) return false;

            if (_rxChannelFilter >= 0 && frame.Channel != (uint)_rxChannelFilter) return false;
            if (!string.IsNullOrEmpty(_rxDirFilter) && frame.Dir != _rxDirFilter) return false;
            if (!_rxFilterEnabled) return true;

            var filter = _rxIdFilter;
            return filter == null || filter.IsMatch(frame);
        }

        private int TraceMode
        {
            get
            {
                if (CmbTraceMode == null || CmbTraceMode.SelectedIndex < 0) return TraceModeAll;
                return CmbTraceMode.SelectedIndex;
            }
        }

        /// <summary>合并 / 变化判断用的键：方向 + 通道 + 帧格式 + ID。</summary>
        private static string TraceKey(CanFrame frame)
        {
            return frame.Dir + "|" + frame.Channel + "|" + frame.Extended + "|" + frame.Id;
        }

        /// <summary>按当前显示模式把一条帧放进列表：全部帧 / 合并同 ID / 只显示变化。</summary>
        private void AppendVisible(CanFrame frame)
        {
            int mode = TraceMode;
            string key = TraceKey(frame);

            if (mode == TraceModeMerge)
            {
                CanFrame row;
                if (_traceRows.TryGetValue(key, out row) && row != null && _visible.Contains(row))
                {
                    row.MergeFrom(frame);
                    return;
                }

                var copy = frame.CloneForTrace();
                _traceRows[key] = copy;
                _visible.Add(copy);
                return;
            }

            if (mode == TraceModeChanged)
            {
                var data = frame.DataText;
                string previous;
                if (_traceLastData.TryGetValue(key, out previous) && previous == data) return;
                _traceLastData[key] = data;
            }

            _visible.Add(frame);
        }

        /// <summary>把本批新值写入历史（去重、按先后淘汰）。</summary>
        private static void RememberHistory(IEnumerable<string> values, List<string> list, HashSet<string> set)
        {
            foreach (var value in values)
            {
                if (!set.Add(value)) continue;
                list.Add(value);
                if (list.Count > 400)
                {
                    set.Remove(list[0]);
                    list.RemoveAt(0);
                }
            }
        }

        /// <summary>过滤/显示模式变化后重建显示列表（不再用 CollectionView.Refresh）。</summary>
        private void RebuildVisible()
        {
            _visible.Clear();
            _traceRows.Clear();
            _traceLastData.Clear();

            foreach (var frame in _frames)
            {
                if (PassesFilter(frame)) AppendVisible(frame);
            }

            while (_visible.Count > _maxRows) _visible.RemoveAt(0);
            if (TxtRows != null) TxtRows.Text = _visible.Count + " / " + _frames.Count + " 条";
        }

        /// <summary>左键点某条：以上下各 10 条做快照，显示在下方分屏窗口；上面的列表继续滚动。</summary>
        private void RxGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 暂停时画面本来就不动，不需要镜像快照
            if (_paused) return;

            var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
            if (row == null) return;

            var item = row.Item as CanFrame;
            var list = _visible;
            int index = item == null ? -1 : list.IndexOf(item);
            if (index < 0) return;

            int from = Math.Max(0, index - 10);
            int to = Math.Min(list.Count - 1, index + 10);

            _snap.Clear();
            for (int i = from; i <= to; i++) _snap.Add(list[i]);

            TxtSnapInfo.Text = string.Format("快照：第 {0}–{1} 条（共 {2} 条，中心 {3}）· 右键关闭",
                from + 1, to + 1, list.Count, item.IdText);
            SnapPanel.Visibility = Visibility.Visible;

            if (_snap.Count > 0) SnapGrid.ScrollIntoView(_snap[0]);
        }

        /// <summary>右键：关闭快照并回到底部跟随。</summary>
        private void RxGrid_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            CloseSnapshot();

            FollowLatest = true;
            if (_visible.Count > 0) RxGrid.ScrollIntoView(_visible[_visible.Count - 1]);
        }

        private void SnapPanel_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            CloseSnapshot();
        }

        private void CloseSnapshot()
        {
            _snap.Clear();
            SnapPanel.Visibility = Visibility.Collapsed;
        }

        private static T FindAncestor<T>(DependencyObject start) where T : DependencyObject
        {
            while (start != null)
            {
                var hit = start as T;
                if (hit != null) return hit;

                var visual = start as Visual;
                start = visual != null ? VisualTreeHelper.GetParent(visual) : LogicalTreeHelper.GetParent(start);
            }
            return null;
        }

        private static ScrollViewer FindScrollViewer(DependencyObject start)
        {
            return FindAncestor<ScrollViewer>(start);
        }

        /// <summary>用户向上滚动时自动取消“跟随最新”，停在当前位置看历史。</summary>
        private void RxGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta > 0)
            {
                FollowLatest = false;
            }
        }

        // ---------------- 发送 ----------------

        private void BtnAddSendGroup_Click(object sender, RoutedEventArgs e)
        {
            AddSendGroup();
        }

        /// <summary>新增一个消息配置组，并补齐全组序号。</summary>
        private void AddSendGroup()
        {
            CreateSendGroup();
            UpdateGroupIndexes();
        }

        private SendGroupPanel CreateSendGroup()
        {
            var group = new SendGroupPanel();
            group.SendRequested += OnGroupSendRequested;
            group.RemoveRequested += RemoveSendGroup;
            group.StatusMessage += Status;

            foreach (var value in _idHistory) group.AddIdHistory(value);
            foreach (var value in _dataHistory) group.AddDataHistory(value);

            _sendGroups.Add(group);
            SendGroupHost.Children.Add(group);
            return group;
        }

        // ---------------- 配置导入 / 导出 ----------------

        /// <summary>程序目录下的配置文件路径。</summary>
        private static string ConfigPath(string fileName)
        {
            return Path.Combine(AppContext.BaseDirectory, fileName);
        }

        private void BtnExportConfig_Click(object sender, RoutedEventArgs e)
        {
            var file = new SendConfigFile();
            file.Channel = (int)SelectedChannelIndex(CmbTxChannel);
            file.Type = CmbTxType.SelectedIndex < 0 ? 1 : CmbTxType.SelectedIndex;

            int dlc;
            file.Dlc = TryGetDlc(out dlc) ? dlc : 8;

            foreach (var group in _sendGroups) file.Groups.Add(group.ExportConfig());

            foreach (var row in _expectRows)
            {
                var option = row.TargetBox.SelectedItem as GroupOption;
                var expect = new ExpectConfig();
                expect.Id = (row.IdBox.Text ?? string.Empty).Trim();
                expect.Group = option == null ? -1 : option.Group.Index;
                expect.Window = WindowMilliseconds(row);
                file.Expectations.Add(expect);
            }

            var path = ConfigPath("trans_config.export.json");
            try
            {
                var json = JsonSerializer.Serialize(file, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                File.WriteAllText(path, json, Encoding.UTF8);
                Status("已导出配置：" + path);
            }
            catch (Exception ex)
            {
                Status("导出配置失败：" + ex.Message);
            }
        }

        private void BtnImportConfig_Click(object sender, RoutedEventArgs e)
        {
            var path = ConfigPath("trans_config.current.json");
            if (!File.Exists(path))
            {
                Status("未找到 trans_config.current.json：可先导出再改名为 current 文件");
                return;
            }

            SendConfigFile file;
            try
            {
                file = JsonSerializer.Deserialize<SendConfigFile>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                Status("导入配置失败：" + ex.Message);
                return;
            }

            if (file == null || file.Groups == null || file.Groups.Count == 0)
            {
                Status("配置文件里没有可用的发送组");
                return;
            }

            ApplySendConfig(file);
            Status("已导入配置：trans_config.current.json（" + file.Groups.Count + " 个发送组）");
        }

        private void BtnClearConfig_Click(object sender, RoutedEventArgs e)
        {
            ResetSendPanel();
            Status("已清空界面配置（json 文件未改动）");
        }

        /// <summary>清空所有组与预期回复，并恢复公共项默认值。</summary>
        private void ResetSendPanel()
        {
            ClearSendPanel();
            if (CmbTxChannel.Items.Count > 0) CmbTxChannel.SelectedIndex = 0;
            CmbTxType.SelectedIndex = 1;
            CmbTxDlc.SelectedIndex = 2;
            AddSendGroup();
        }

        private void ClearSendPanel()
        {
            foreach (var group in _sendGroups) group.StopSending();
            _sendGroups.Clear();
            SendGroupHost.Children.Clear();

            _expectRows.Clear();
            ExpectHost.Children.Clear();
        }

        private void ApplySendConfig(SendConfigFile file)
        {
            ClearSendPanel();

            if (file.Channel >= 0 && file.Channel < CmbTxChannel.Items.Count)
            {
                CmbTxChannel.SelectedIndex = file.Channel;
            }
            if (file.Type >= 0 && file.Type < CmbTxType.Items.Count) CmbTxType.SelectedIndex = file.Type;
            CmbTxDlc.SelectedIndex = file.Dlc == 2 ? 0 : file.Dlc == 4 ? 1 : 2;

            foreach (var config in file.Groups)
            {
                var group = CreateSendGroup();
                group.ApplyConfig(config);
            }
            UpdateGroupIndexes();

            if (file.Expectations == null) return;
            foreach (var expect in file.Expectations)
            {
                AddExpectRow();
                var row = _expectRows[_expectRows.Count - 1];
                row.IdBox.Text = expect.Id ?? string.Empty;
                row.WindowBox.SelectedIndex = expect.Window <= 200 ? 0 : expect.Window >= 800 ? 2 : 1;

                for (int i = 0; i < row.TargetBox.Items.Count; i++)
                {
                    var option = row.TargetBox.Items[i] as GroupOption;
                    if (option != null && option.Group.Index == expect.Group)
                    {
                        row.TargetBox.SelectedIndex = i;
                        break;
                    }
                }
            }
        }

        private void RemoveSendGroup(SendGroupPanel group)
        {
            if (_sendGroups.Count <= 1)
            {
                Status("至少保留一个发送组");
                return;
            }

            group.StopSending();
            _sendGroups.Remove(group);
            SendGroupHost.Children.Remove(group);

            for (int i = _expectRows.Count - 1; i >= 0; i--)
            {
                if (_expectRows[i].Target == group) RemoveExpectRow(_expectRows[i]);
            }

            UpdateGroupIndexes();
        }

        /// <summary>重排组序号、控制最后一个组的减号，并同步预期回复的对应组下拉。</summary>
        private void UpdateGroupIndexes()
        {
            for (int i = 0; i < _sendGroups.Count; i++) _sendGroups[i].SetIndex(i);
            foreach (var group in _sendGroups) group.SetRemovable(_sendGroups.Count > 1);
            RefreshExpectTargets();
        }

        private bool OnGroupSendRequested(SendGroupPanel group)
        {
            var device = _device;
            if (device == null || !device.IsOpen)
            {
                Status("请先在上方设备栏点击 Attach 连接设备");
                return false;
            }

            string error;
            CanFrame frame;
            if (!TryBuildFrame(group, out frame, out error))
            {
                Status(error);
                return false;
            }

            if (!TransmitFrame(frame, true, FrameSource.Manual)) return false;

            group.LastChannel = frame.Channel;
            return true;
        }

        private void BtnAddExpect_Click(object sender, RoutedEventArgs e)
        {
            AddExpectRow();
        }

        /// <summary>新增一条预期回复：预期 ID + 对应组 + 检查窗口 + 结果色块。</summary>
        private void AddExpectRow()
        {
            var row = new ExpectRow();

            var grid = new Grid();
            grid.Margin = new Thickness(0, 0, 0, 4);
            // 组/窗口/结果用比例列，宽度不足时自动压缩，保证最右侧“删除组”永远完整可见
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });

            var idBox = new SuggestBox();
            idBox.Height = 24;
            idBox.Width = 88;
            idBox.FontFamily = new FontFamily("Consolas");
            idBox.VerticalAlignment = VerticalAlignment.Center;
            idBox.ToolTip = "期望收到的回复 ID（十六进制）";
            foreach (var value in _idHistory) idBox.AddHistory(value);
            grid.Children.Add(idBox);

            var targetBox = new ComboBox();
            targetBox.FontSize = 12;
            targetBox.VerticalAlignment = VerticalAlignment.Center;
            targetBox.ToolTip = "这条预期对应哪个发送组";
            Grid.SetColumn(targetBox, 2);
            grid.Children.Add(targetBox);

            var windowBox = new ComboBox();
            windowBox.ItemsSource = new[] { "200ms", "500ms", "800ms" };
            windowBox.SelectedIndex = 1;
            windowBox.FontSize = 12;
            windowBox.VerticalAlignment = VerticalAlignment.Center;
            windowBox.ToolTip = "触发后在这个时间窗内查找回复";
            Grid.SetColumn(windowBox, 4);
            grid.Children.Add(windowBox);

            var result = new Border();
            result.Height = 18;
            result.VerticalAlignment = VerticalAlignment.Center;
            result.CornerRadius = new CornerRadius(3);
            result.BorderThickness = new Thickness(1);
            result.BorderBrush = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
            result.Background = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB));
            result.ToolTip = "未触发";
            Grid.SetColumn(result, 6);
            grid.Children.Add(result);

            var remove = new Button();
            remove.Content = "删除组";
            remove.Width = 62;
            remove.Height = 22;
            // 默认按钮样式带最小宽度，会把 62 宽的按钮撑大后被单元格裁掉，必须清零
            remove.MinWidth = 0;
            remove.MinHeight = 0;
            remove.HorizontalAlignment = HorizontalAlignment.Left;
            remove.FontSize = 12;
            remove.Padding = new Thickness(0);
            remove.Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));
            remove.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB));
            remove.ToolTip = "删除这条预期回复";
            Grid.SetColumn(remove, 8);
            grid.Children.Add(remove);

            row.TargetBox = targetBox;
            row.WindowBox = windowBox;
            row.IdBox = idBox;
            row.ResultBlock = result;
            row.Root = grid;

            targetBox.SelectionChanged += (s, e) =>
            {
                var option = targetBox.SelectedItem as GroupOption;
                row.Target = option == null ? null : option.Group;
            };
            remove.Click += (s, e) => RemoveExpectRow(row);

            _expectRows.Add(row);
            ExpectHost.Children.Add(grid);

            RefreshExpectTargets();
        }

        private void RemoveExpectRow(ExpectRow row)
        {
            _expectRows.Remove(row);
            ExpectHost.Children.Remove(row.Root);
        }

        /// <summary>按当前发送组重建 responseTo 下拉，尽量保留原选择。</summary>
        private void RefreshExpectTargets()
        {
            var options = new List<GroupOption>();
            foreach (var group in _sendGroups) options.Add(new GroupOption { Group = group });

            foreach (var row in _expectRows)
            {
                var current = row.Target;
                row.TargetBox.ItemsSource = options;

                GroupOption pick = null;
                foreach (var option in options)
                {
                    if (option.Group == current)
                    {
                        pick = option;
                        break;
                    }
                }
                if (pick == null && options.Count > 0) pick = options[0];

                row.TargetBox.SelectedItem = pick;
                row.Target = pick == null ? null : pick.Group;
            }
        }

        private void StopAllSendGroups()
        {
            foreach (var group in _sendGroups) group.StopSending();
        }

        private bool TransmitFrame(CanFrame frame, bool echo, FrameSource source = FrameSource.None, bool record = true)
        {
            var device = _device;
            if (device == null || !device.IsOpen) return false;

            int sent;
            try
            {
                sent = device.Transmit(frame.Channel, new[] { frame.ToVciObject() }, 1);
            }
            catch (Exception ex)
            {
                Status("发送异常：" + ex.Message);
                return false;
            }

            if (sent != 1)
            {
                Status("发送失败：通道未启动或总线异常");
                return false;
            }

            _txCount++;
            CountChannel(_txByChannel, frame.Channel);
            RecordBus(frame);

            // 录制只收手动发送（蓝色标）的帧
            var recorder = _sendRecorder;
            if (record && recorder != null && source == FrameSource.Manual)
            {
                frame.Time = DateTime.Now;
                recorder.Write(frame);
                TxtRecordInfo.Text = "录制中：" + recorder.Count + " 帧";
            }

            if (echo) _incoming.Enqueue(CloneForDisplay(frame, "TX", source));
            return true;
        }

        private static CanFrame CloneForDisplay(CanFrame source, string direction, FrameSource tag)
        {
            var frame = new CanFrame();
            frame.Time = DateTime.Now;
            frame.Channel = source.Channel;
            frame.Dir = direction;
            frame.Extended = source.Extended;
            frame.Remote = source.Remote;
            frame.Id = source.Id;
            frame.Data = source.Data;
            frame.Dlc = source.Dlc;
            frame.Source = tag;
            return frame;
        }

        private bool TryBuildFrame(SendGroupPanel group, out CanFrame frame, out string error)
        {
            frame = null;
            error = null;

            int typeIndex = CmbTxType.SelectedIndex < 0 ? 0 : CmbTxType.SelectedIndex;
            bool extended = typeIndex == 1 || typeIndex == 3;
            bool remote = typeIndex >= 2;

            uint id;
            if (!TryParseId(group.IdText, out id, out error)) return false;

            if (extended)
            {
                if (id > 0x1FFFFFFF)
                {
                    error = "扩展帧 ID 不能超过 0x1FFFFFFF";
                    return false;
                }
            }
            else if (id > 0x7FF)
            {
                error = "标准帧 ID 不能超过 0x7FF";
                return false;
            }

            byte[] data;
            if (remote)
            {
                data = new byte[0];
            }
            else
            {
                if (!TryParseBytes(group.DataText, out data, out error)) return false;

                int dlc;
                if (!TryGetDlc(out dlc))
                {
                    error = "请选择 DLC（2/4/8）";
                    return false;
                }

                if (dlc != data.Length)
                {
                    var adjusted = new byte[dlc];
                    Array.Copy(data, adjusted, Math.Min(dlc, data.Length));
                    data = adjusted;
                }
            }

            frame = new CanFrame();
            frame.Time = DateTime.Now;
            frame.Channel = SelectedChannelIndex(CmbTxChannel);
            frame.Dir = "TX";
            frame.Extended = extended;
            frame.Remote = remote;
            frame.Id = id;
            frame.Data = data;
            frame.Dlc = data.Length;
            return true;
        }

        private bool TryGetDlc(out int dlc)
        {
            dlc = 8;
            var item = CmbTxDlc.SelectedItem as ComboBoxItem;
            if (item == null) return false;
            return int.TryParse(item.Content as string, out dlc);
        }

        // ---------------- 列表工具 ----------------

        // ---------------- 接收过滤 / 关注 / 数据提示 ----------------

        private void TxtRxIdFilter_TextChanged(object sender, TextChangedEventArgs e)
        {
            IdFilter filter;
            string error;
            if (!IdFilter.TryParse(TxtRxIdFilter.Text, out filter, out error))
            {
                TxtRxIdFilter.Foreground = Brushes.Firebrick;
                TxtRxIdFilter.ToolTip = error;
                return;
            }

            TxtRxIdFilter.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));
            TxtRxIdFilter.ToolTip = filter.RuleCount == 0
                ? "未设置条件。逗号=或，X=通配一位，a~b=范围。"
                : filter.RuleCount + " 条规则，点“启用”后生效";
        }

        /// <summary>一个按钮切换过滤的启用/停用。</summary>
        private void BtnFilterToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_rxFilterEnabled)
            {
                _rxFilterEnabled = false;

                TxtRxIdFilter.IsEnabled = true;
                BtnFilterToggle.Content = "启用";
                BtnFilterToggle.ToolTip = "启用后按条件过滤列表";

                RebuildVisible();
                Status("过滤已停用，可继续编辑条件");
                return;
            }

            IdFilter filter;
            string error;
            if (!IdFilter.TryParse(TxtRxIdFilter.Text, out filter, out error))
            {
                Status("过滤条件无效：" + error);
                TxtRxIdFilter.Foreground = Brushes.Firebrick;
                return;
            }

            _rxIdFilter = filter.RuleCount == 0 ? null : filter;
            _rxFilterEnabled = true;

            TxtRxIdFilter.IsEnabled = false;
            BtnFilterToggle.Content = "停用";
            BtnFilterToggle.ToolTip = "点击停用过滤，恢复显示全部";

            RebuildVisible();
            Status(_rxIdFilter == null
                ? "过滤已启用（未填条件，显示全部）"
                : "过滤已启用：" + filter.RuleCount + " 条规则");
        }

        private void TxtWatch_TextChanged(object sender, TextChangedEventArgs e)
        {
            IdFilter filter;
            string error;
            if (!IdFilter.TryParse(TxtWatch.Text, out filter, out error))
            {
                TxtWatch.Foreground = Brushes.Firebrick;
                TxtWatch.ToolTip = error;
                return;
            }

            _watchFilter = filter.RuleCount == 0 ? null : filter;
            TxtWatch.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));
            TxtWatch.ToolTip = filter.RuleCount == 0
                ? "未设置关注。命中规则的报文会在列表右上角弹气泡。"
                : "已关注 " + filter.RuleCount + " 条规则";
        }

        private void CmbRxChannel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _rxChannelFilter = CmbRxChannel.SelectedIndex <= 0 ? -1 : CmbRxChannel.SelectedIndex - 1;
            RebuildVisible();
        }

        /// <summary>方向过滤：全部 / 只看 RX / 只看 TX。</summary>
        private void CmbRxDir_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int index = CmbRxDir.SelectedIndex;
            _rxDirFilter = index == 1 ? "RX" : index == 2 ? "TX" : null;
            RebuildVisible();
        }

        /// <summary>显示模式：全部帧 / 合并同 ID / 只显示变化。</summary>
        private void CmbTraceMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RebuildVisible();
        }

        private void TxtKeepCount_TextChanged(object sender, TextChangedEventArgs e)
        {
            int value;
            if (!int.TryParse((TxtKeepCount.Text ?? string.Empty).Trim(), out value)) return;

            _maxRows = Math.Max(20, Math.Min(20000, value));
        }

        private void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            if (!_paused)
            {
                // 暂停 = 把当前 buffer 显示的这份内容拷一份用于显示，后台 buffer 继续照常滚动
                _frozen.Clear();
                foreach (var frame in _visible) _frozen.Add(frame);
                RxGrid.ItemsSource = _frozen;

                _paused = true;
                BtnPause.Content = "继续";
                TxtRows.Text = _frozen.Count + " / " + _frames.Count + " 条";
                Status("已暂停：正在看的是暂停那一刻的拷贝，后台 buffer 仍在滚动");
                return;
            }

            // 恢复 = 丢掉拷贝，界面重新按后台 buffer 显示
            _paused = false;
            RxGrid.ItemsSource = _visible;
            BtnPause.Content = "暂停";
            FollowLatest = true;
            if (_visible.Count > 0) RxGrid.ScrollIntoView(_visible[_visible.Count - 1]);
            TxtRows.Text = _visible.Count + " / " + _frames.Count + " 条";
            Status("已恢复实时显示");
        }

        // ---------------- 预期回复 ----------------

        /// <summary>周期性检查每条预期回复：绿=命中，红=未命中，灰=被冲掉或未触发。</summary>
        private void EvaluateExpectations()
        {
            if (_expectRows.Count == 0) return;

            foreach (var row in _expectRows)
            {
                var group = row.Target;
                if (group == null)
                {
                    SetExpectResult(row, "未触发", 0x9C, 0xA3, 0xAF);
                    continue;
                }

                var text = (row.IdBox.Text ?? string.Empty).Trim();
                if (text.Length == 0)
                {
                    SetExpectResult(row, "未填 ID", 0x9C, 0xA3, 0xAF);
                    continue;
                }

                uint id;
                string error;
                if (!TryParseId(text, out id, out error))
                {
                    SetExpectResult(row, "ID 无效", 0xDC, 0x26, 0x26);
                    continue;
                }

                if (!group.HasRun)
                {
                    SetExpectResult(row, "未触发", 0x9C, 0xA3, 0xAF);
                    continue;
                }

                int window = WindowMilliseconds(row);
                DateTime from;
                DateTime to;
                if (group.RunActive)
                {
                    from = group.LastSendTime;
                    to = from.AddMilliseconds(window);
                }
                else
                {
                    from = group.RunStart;
                    to = group.RunEnd.AddMilliseconds(window);
                }

                var hit = FindRxFrame(group.LastChannel, id, from, to);
                if (hit != null)
                {
                    int delay = (int)Math.Max(0, (hit.Time - from).TotalMilliseconds);
                    hit.Source = FrameSource.Expect;   // 命中预期回复的帧在列表里标红
                    SetExpectResult(row, "已回复 " + delay + "ms", 0x10, 0xB9, 0x81);
                    ShowReplyCardOnce(row, group, id, hit);
                    continue;
                }

                if (from < _rxEvictedThrough)
                {
                    SetExpectResult(row, "已冲掉", 0x9C, 0xA3, 0xAF);
                    continue;
                }

                if (DateTime.Now < to)
                {
                    SetExpectResult(row, "等待…", 0x6B, 0x72, 0x80);
                    continue;
                }

                SetExpectResult(row, "未回复", 0xEF, 0x44, 0x44);
            }
        }

        private static int WindowMilliseconds(ExpectRow row)
        {
            switch (row.WindowBox.SelectedIndex)
            {
                case 0: return 200;
                case 2: return 800;
                default: return 500;
            }
        }

        /// <summary>在接收缓冲里按通道 + ID + 时间窗查找回复（按时间倒序找最近的）。</summary>
        private CanFrame FindRxFrame(uint channel, uint id, DateTime from, DateTime to)
        {
            for (int i = _rxBuffer.Count - 1; i >= 0; i--)
            {
                var frame = _rxBuffer[i];
                if (frame.Time > to) continue;
                if (frame.Time < from) break;
                if (frame.Id == id && frame.Channel == channel) return frame;
            }
            return null;
        }

        private void SetExpectResult(ExpectRow row, string text, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            row.ResultBlock.Background = brush;
            row.ResultBlock.BorderBrush = brush;
            row.ResultBlock.ToolTip = text;
        }

        /// <summary>同一次触发、同一 ID 只弹一次绿色卡片。</summary>
        private void ShowReplyCardOnce(ExpectRow row, SendGroupPanel group, uint id, CanFrame frame)
        {
            if (row.LastCardRun == group.RunStart && row.LastCardId == id) return;

            row.LastCardRun = group.RunStart;
            row.LastCardId = id;
            ShowReplyCard(frame, "组 " + group.Index);
        }

        private void ShowReplyCard(CanFrame frame, string label)
        {
            var border = new Border();
            border.Background = new SolidColorBrush(Color.FromRgb(0xEC, 0xFD, 0xF5));
            border.BorderBrush = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
            border.BorderThickness = new Thickness(1);
            border.CornerRadius = new CornerRadius(6);
            border.Padding = new Thickness(10, 6, 12, 6);
            border.Margin = new Thickness(0, 0, 0, 6);
            border.MinWidth = 220;

            var panel = new StackPanel();

            var head = new TextBlock();
            head.Text = "✓ 预期回复 · " + label + " · " + frame.ChannelText + " · 0x" + frame.IdText;
            head.FontWeight = FontWeights.SemiBold;
            head.Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x5F, 0x46));
            panel.Children.Add(head);

            var data = new TextBlock();
            data.Text = frame.Dlc <= 0 ? "（无数据）" : "DLC " + frame.Dlc + " · " + frame.DataText;
            data.FontFamily = new FontFamily("Consolas");
            data.Foreground = new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51));
            data.Margin = new Thickness(0, 2, 0, 0);
            panel.Children.Add(data);

            border.Child = panel;

            var transform = new TranslateTransform(0, 18);
            border.RenderTransform = transform;

            BubbleHost.Children.Insert(0, border);
            while (BubbleHost.Children.Count > 4) BubbleHost.Children.RemoveAt(BubbleHost.Children.Count - 1);

            var rise = new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260));
            rise.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
            transform.BeginAnimation(TranslateTransform.YProperty, rise);

            var timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromSeconds(5);
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(600));
                fade.Completed += (s2, e2) => BubbleHost.Children.Remove(border);
                border.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            timer.Start();
        }

        private void ShowWatchBubble(CanFrame frame)
        {
            var border = new Border();
            border.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF9, 0xE6));
            border.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            border.BorderThickness = new Thickness(1);
            border.CornerRadius = new CornerRadius(6);
            border.Padding = new Thickness(10, 6, 12, 6);
            border.Margin = new Thickness(0, 0, 0, 6);
            border.MinWidth = 210;

            var panel = new StackPanel();

            var head = new TextBlock();
            head.Text = "关注 · " + frame.ChannelText + " · 0x" + frame.IdText;
            head.FontWeight = FontWeights.SemiBold;
            head.Foreground = new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E));
            panel.Children.Add(head);

            var data = new TextBlock();
            data.Text = frame.Dlc <= 0 ? "（无数据）" : "DLC " + frame.Dlc + " · " + frame.DataText;
            data.FontFamily = new FontFamily("Consolas");
            data.Foreground = new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51));
            data.Margin = new Thickness(0, 2, 0, 0);
            panel.Children.Add(data);

            var time = new TextBlock();
            time.Text = frame.TimeText;
            time.FontSize = 11;
            time.Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
            time.Margin = new Thickness(0, 2, 0, 0);
            panel.Children.Add(time);

            border.Child = panel;

            BubbleHost.Children.Insert(0, border);
            while (BubbleHost.Children.Count > 4) BubbleHost.Children.RemoveAt(BubbleHost.Children.Count - 1);

            var timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromSeconds(3);
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(400));
                fade.Completed += (s2, e2) => BubbleHost.Children.Remove(border);
                border.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            timer.Start();
        }

        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            _frames.Clear();
            _visible.Clear();
            _frozen.Clear();
            _traceRows.Clear();
            _traceLastData.Clear();
            foreach (var stat in _busStats.Values) stat.PeakLoad = 0;
            _paused = false;
            BtnPause.Content = "暂停";
            RxGrid.ItemsSource = _visible;
            FollowLatest = true;
            CloseSnapshot();
            TxtRows.Text = "0 / 0 条";
            Status("列表已清空");
        }

        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            if (_frames.Count == 0)
            {
                Status("当前没有可导出的报文");
                return;
            }

            var dialog = new SaveFileDialog();
            dialog.Filter = "CSV 文件|*.csv";
            dialog.FileName = "can_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv";
            if (dialog.ShowDialog(this) != true) return;

            var builder = new StringBuilder();
            builder.AppendLine("Time,Channel,Dir,Type,Id,Dlc,Data");
            foreach (var frame in _frames) builder.AppendLine(frame.ToCsv());

            File.WriteAllText(dialog.FileName, builder.ToString(), Encoding.UTF8);
            Status("已导出 " + _frames.Count + " 条到 " + dialog.FileName);
        }

        // ---------------- 录制回放（CSV） ----------------

        /// <summary>录制手动发送（蓝色标）的过程，停止后保存为 record.current.csv。</summary>
        private void BtnRecordToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_sendRecorder == null)
            {
                var path = Path.Combine(AppContext.BaseDirectory, "record.current.csv");
                try
                {
                    _sendRecorder = SendRecorder.Create(path);
                }
                catch (Exception ex)
                {
                    Status("无法创建录制文件：" + ex.Message);
                    return;
                }

                BtnRecordToggle.Content = "停止录制";
                TxtRecordInfo.Text = "录制中：0 帧";
                Status("开始录制手动发送，停止后保存到 record.current.csv");
                return;
            }

            var count = _sendRecorder.Count;
            _sendRecorder.Dispose();
            _sendRecorder = null;
            BtnRecordToggle.Content = "开始录制";
            TxtRecordInfo.Text = "已保存 " + count + " 帧 → record.current.csv";
            Status("录制结束，共 " + count + " 帧，已保存 record.current.csv");
        }

        private void BtnPlaybackOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_playbackRunning)
            {
                Status("回放进行中，先停止再换文件");
                return;
            }

            var dialog = new OpenFileDialog();
            dialog.Filter = "CSV 回放文件|*.csv";
            dialog.InitialDirectory = AppContext.BaseDirectory;
            if (dialog.ShowDialog(this) != true) return;

            LoadPlaybackFile(dialog.FileName);
        }

        /// <summary>直接载入上一次录制的结果（record.current.csv）。</summary>
        private void BtnPlaybackLast_Click(object sender, RoutedEventArgs e)
        {
            if (_playbackRunning)
            {
                Status("回放进行中，先停止再载入");
                return;
            }

            var path = Path.Combine(AppContext.BaseDirectory, "record.current.csv");
            if (!File.Exists(path))
            {
                Status("还没有录制结果：先点“开始录制”，再手动发几帧");
                return;
            }

            LoadPlaybackFile(path);
        }

        private void LoadPlaybackFile(string path)
        {
            List<PlaybackItem> items;
            try
            {
                items = PlaybackFile.Load(path);
            }
            catch (Exception ex)
            {
                Status("读取回放文件失败：" + ex.Message);
                return;
            }

            if (items.Count == 0)
            {
                Status("这个文件里没有可回放的报文");
                return;
            }

            _playbackItems.Clear();
            _playbackItems.AddRange(items);
            _playbackPath = path;

            _playbackCum = new long[_playbackItems.Count];
            long total = 0;
            for (int i = 0; i < _playbackItems.Count; i++)
            {
                total += _playbackItems[i].DtMs;
                _playbackCum[i] = total;
            }

            TxtPlaybackFile.Text = Path.GetFileName(path);
            TxtPlaybackFile.ToolTip = path;
            TxtPlaybackInfo.Text = "0 / " + _playbackItems.Count + " 条，总时长 " + FormatDuration(total);
            Status("已载入 " + _playbackItems.Count + " 条回放报文");
        }

        private void BtnPlaybackStart_Click(object sender, RoutedEventArgs e)
        {
            if (_playbackRunning && _playbackPaused)
            {
                ResumePlayback();
                return;
            }

            if (_playbackRunning) return;

            StartPlayback();
        }

        private void BtnPlaybackPause_Click(object sender, RoutedEventArgs e)
        {
            if (!_playbackRunning) return;
            PausePlayback();
        }

        private void BtnPlaybackStop_Click(object sender, RoutedEventArgs e)
        {
            StopPlayback("回放已停止");
        }

        private void StartPlayback()
        {
            if (_playbackItems.Count == 0)
            {
                Status("请先选择 CSV 回放文件");
                return;
            }

            var device = _device;
            if (device == null || !device.IsOpen)
            {
                Status("请先在上方设备栏点击 Attach 连接设备");
                return;
            }

            if (TxTabs.SelectedIndex != 1)
            {
                TxTabs.SelectedIndex = 1;
                if (TxTabs.SelectedIndex != 1) return;
            }

            _playbackRunning = true;
            _playbackPaused = false;
            _playbackIndex = 0;
            _playbackElapsedMs = 0;
            _playbackWatch = System.Diagnostics.Stopwatch.StartNew();

            if (_playbackTimer == null)
            {
                _playbackTimer = new DispatcherTimer(DispatcherPriority.Send);
                _playbackTimer.Interval = TimeSpan.FromMilliseconds(5);
                _playbackTimer.Tick += PlaybackTimer_Tick;
            }
            _playbackTimer.Start();

            BtnPlaybackStart.IsEnabled = false;
            BtnPlaybackPause.IsEnabled = true;
            BtnPlaybackStop.IsEnabled = true;
            BtnPlaybackPause.Content = "暂停";
            BtnPlaybackOpen.IsEnabled = false;
            BtnPlaybackLast.IsEnabled = false;

            Status("开始回放，共 " + _playbackItems.Count + " 条");
        }

        private void PausePlayback()
        {
            _playbackPaused = true;
            if (_playbackWatch != null)
            {
                _playbackElapsedMs += _playbackWatch.ElapsedMilliseconds;
                _playbackWatch.Reset();
            }
            BtnPlaybackPause.Content = "继续";
            BtnPlaybackPause.IsEnabled = true;
            BtnPlaybackStart.IsEnabled = false;
            Status("回放已暂停（" + _playbackIndex + " / " + _playbackItems.Count + "）");
        }

        private void ResumePlayback()
        {
            _playbackPaused = false;
            if (_playbackWatch == null) _playbackWatch = new System.Diagnostics.Stopwatch();
            _playbackWatch.Restart();
            BtnPlaybackPause.Content = "暂停";
            Status("继续回放");
        }

        private void StopPlayback(string message)
        {
            if (_playbackTimer != null) _playbackTimer.Stop();
            if (_playbackWatch != null)
            {
                _playbackWatch.Reset();
                _playbackWatch = null;
            }

            _playbackRunning = false;
            _playbackPaused = false;
            _playbackElapsedMs = 0;

            BtnPlaybackStart.IsEnabled = true;
            BtnPlaybackPause.IsEnabled = false;
            BtnPlaybackPause.Content = "暂停";
            BtnPlaybackStop.IsEnabled = false;
            BtnPlaybackOpen.IsEnabled = true;
            BtnPlaybackLast.IsEnabled = true;

            if (!string.IsNullOrEmpty(message)) Status(message);
        }

        private void PlaybackTimer_Tick(object sender, EventArgs e)
        {
            if (!_playbackRunning || _playbackPaused) return;

            var device = _device;
            if (device == null || !device.IsOpen)
            {
                StopPlayback("设备已断开，回放停止");
                return;
            }

            long elapsed = _playbackElapsedMs + (_playbackWatch == null ? 0 : _playbackWatch.ElapsedMilliseconds);
            elapsed = (long)(elapsed * PlaybackSpeed());
            int channel = CmbPlaybackChannel.SelectedIndex < 0 ? 0 : CmbPlaybackChannel.SelectedIndex;

            while (_playbackIndex < _playbackItems.Count && _playbackCum[_playbackIndex] <= elapsed)
            {
                var item = _playbackItems[_playbackIndex];

                var frame = new CanFrame();
                frame.Time = DateTime.Now;
                frame.Channel = (uint)channel;
                frame.Id = item.Id;
                frame.Extended = item.Extended;
                frame.Remote = item.Remote;
                frame.Dlc = item.Dlc;
                frame.Data = item.Data;
                frame.Dir = "TX";

                if (!TransmitFrame(frame, true, FrameSource.Replay))
                {
                    StopPlayback("回放中断：第 " + (_playbackIndex + 1) + " 条发送失败");
                    return;
                }

                _playbackIndex++;
            }

            TxtPlaybackInfo.Text = _playbackIndex + " / " + _playbackItems.Count + " 条";

            if (_playbackIndex >= _playbackItems.Count)
            {
                if (ChkPlaybackLoop.IsChecked == true)
                {
                    // 循环：时间轴归零，从头再来
                    _playbackIndex = 0;
                    _playbackElapsedMs = 0;
                    if (_playbackWatch != null) _playbackWatch.Restart();
                    return;
                }

                StopPlayback("回放完成，共 " + _playbackItems.Count + " 条");
            }
        }

        /// <summary>回放倍速：0.5 / 1 / 2 / 5。</summary>
        private double PlaybackSpeed()
        {
            switch (CmbPlaybackSpeed.SelectedIndex)
            {
                case 0: return 0.5;
                case 2: return 2.0;
                case 3: return 5.0;
                default: return 1.0;
            }
        }

        private static string FormatDuration(long milliseconds)
        {
            var span = TimeSpan.FromMilliseconds(milliseconds);
            if (span.TotalHours >= 1) return string.Format("{0:0}:{1:00}:{2:00}", (int)span.TotalHours, span.Minutes, span.Seconds);
            return string.Format("{0:0}:{1:00}", span.Minutes, span.Seconds);
        }

        /// <summary>切换页签：有任务在跑时先确认，避免手动/回放两路同时发。</summary>
        private void TxTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_tabSyncing) return;
            if (!ReferenceEquals(e.OriginalSource, TxTabs)) return;

            bool manualRunning = false;
            foreach (var group in _sendGroups)
            {
                if (group.RunActive)
                {
                    manualRunning = true;
                    break;
                }
            }

            bool playbackRunning = _playbackRunning;
            if (!manualRunning && !playbackRunning) return;

            var answer = MessageBox.Show(
                manualRunning ? "手动触发的发送组还在循环发送，切换到其它页会先停止它。继续吗？"
                              : "录制回放还在进行，切换到其它页会先停止它。继续吗？",
                "切换页签", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK)
            {
                _tabSyncing = true;
                try
                {
                    TxTabs.SelectedIndex = e.RemovedItems.Count > 0 && e.RemovedItems[0] is System.Windows.Controls.TabItem
                        ? TxTabs.Items.IndexOf(e.RemovedItems[0])
                        : 0;
                }
                finally
                {
                    _tabSyncing = false;
                }
                return;
            }

            if (manualRunning)
            {
                foreach (var group in _sendGroups) group.StopSending();
                Status("已停止发送组");
            }

            if (playbackRunning) StopPlayback("已停止回放");
        }

        // ---------------- UDS ----------------

        private async void BtnUdsSend_Click(object sender, RoutedEventArgs e)
        {
            await SendUdsAsync(TxtUdsReq.Text);
        }

        private void Preset_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as System.Windows.Controls.Button;
            if (button == null) return;

            var tag = button.Tag as string;
            if (string.IsNullOrEmpty(tag)) return;

            TxtUdsReq.Text = tag;
            _ = SendUdsAsync(tag);
        }

        private void BtnUdsClear_Click(object sender, RoutedEventArgs e)
        {
            TxtUdsLog.Clear();
        }

        private async Task SendUdsAsync(string requestText)
        {
            var device = _device;
            if (device == null || !device.IsOpen)
            {
                AppendUds("! 请先在上方设备栏点击 Attach 连接设备");
                return;
            }

            string error;
            byte[] payload;
            if (!TryParseBytes(requestText, out payload, out error))
            {
                AppendUds("! " + error);
                return;
            }
            if (payload.Length == 0)
            {
                AppendUds("! 请求内容为空");
                return;
            }

            uint txId;
            uint rxId;
            if (!TryParseId(TxtUdsTxId.Text, out txId, out error))
            {
                AppendUds("! 请求 ID：" + error);
                return;
            }
            if (!TryParseId(TxtUdsRxId.Text, out rxId, out error))
            {
                AppendUds("! 响应 ID：" + error);
                return;
            }

            int timeout;
            if (!int.TryParse((TxtUdsTimeout.Text ?? "1000").Trim(), out timeout) || timeout <= 0) timeout = 1000;

            var uds = _uds;
            if (uds == null)
            {
                uds = new UdsClient();
                uds.Transmit = TxUdsFrame;
                _uds = uds;
            }

            uds.TxId = txId;
            uds.RxId = rxId;
            uds.ExtendedId = ChkUdsExt.IsChecked == true;
            uds.Channel = SelectedChannelIndex(CmbUdsChannel);

            BtnUdsSend.IsEnabled = false;
            try
            {
                var response = await uds.RequestAsync(payload, timeout, CancellationToken.None);
                AppendUds("> " + Hex(payload));
                AppendUds("< " + Hex(response) + "    " + DescribeResponse(response));
            }
            catch (Exception ex)
            {
                AppendUds("> " + Hex(payload));
                AppendUds("! " + ex.Message);
            }
            finally
            {
                BtnUdsSend.IsEnabled = true;
            }
        }

        private bool TxUdsFrame(CanFrame frame)
        {
            return TransmitFrame(frame, false);
        }

        private void AppendUds(string line)
        {
            TxtUdsLog.AppendText(line + Environment.NewLine);
            TxtUdsLog.ScrollToEnd();
        }

        private static string DescribeResponse(byte[] response)
        {
            if (response == null || response.Length == 0) return string.Empty;

            if (response[0] == 0x7F)
            {
                if (response.Length >= 3)
                {
                    return string.Format("否定响应 · 服务 0x{0:X2} · NRC 0x{1:X2}（{2}）",
                        response[1], response[2], NrcText(response[2]));
                }
                return "否定响应（长度不足）";
            }

            return string.Format("肯定响应 · 共 {0} 字节", response.Length);
        }

        private static string NrcText(byte nrc)
        {
            switch (nrc)
            {
                case 0x10: return "通用拒绝";
                case 0x11: return "服务不支持";
                case 0x12: return "子功能不支持或格式无效";
                case 0x13: return "报文长度或格式错误";
                case 0x14: return "响应过长";
                case 0x21: return "忙，请重试";
                case 0x22: return "条件不满足";
                case 0x24: return "请求序列错误";
                case 0x31: return "请求超出范围";
                case 0x33: return "安全访问被拒";
                case 0x35: return "密钥无效";
                case 0x36: return "超出尝试次数";
                case 0x37: return "延时未到";
                case 0x70: return "上传下载不被接受";
                case 0x71: return "传输数据挂起";
                case 0x72: return "编程失败";
                case 0x73: return "块序号错误";
                case 0x78: return "响应挂起，继续等待";
                case 0x7E: return "当前会话不支持该子功能";
                case 0x7F: return "当前会话不支持该服务";
                default: return "未知 NRC";
            }
        }

        // ---------------- 控制面板 ----------------

        private void BtnLoadPanel_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog();
            dialog.Filter = "JSON 配置文件|*.json|所有文件|*.*";
            if (dialog.ShowDialog(this) != true) return;

            LoadPanelFile(dialog.FileName);
        }

        /// <summary>重新载入：把磁盘上的信号库和面板 JSON 重新读一遍，改完文件不用重开程序。</summary>
        private void BtnReloadPanel_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_panelPath))
            {
                Status("还没有载入面板：请先点“载入面板…”");
                return;
            }

            if (!string.IsNullOrEmpty(_signalPath))
            {
                SignalDatabase db;
                string error;
                if (SignalDatabaseLoader.TryLoad(_signalPath, out db, out error))
                {
                    _signalDb = db;
                    TxtSignalPath.Text = db.Name + " · " + db.Messages.Count + " 帧 / " + db.SignalCount + " 信号";
                }
                else
                {
                    Status("信号库重新载入失败：" + FirstLine(error));
                }
            }

            _panelShadow.Clear();
            _panelHolds.Clear();
            _panelRemain.Clear();
            _panelNextDue.Clear();
            _panelCycleStopped = false;

            LoadPanelFile(_panelPath);
            Status("已重新载入（信号库 + 面板）：" + TxtPanelPath.Text);
        }

        private void BtnLoadSignals_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog();
            dialog.Filter = "信号库 JSON|*.json|所有文件|*.*";
            if (dialog.ShowDialog(this) != true) return;

            LoadSignalFile(dialog.FileName);
        }

        private void LoadSignalFile(string path)
        {
            SignalDatabase db;
            string error;
            if (!SignalDatabaseLoader.TryLoad(path, out db, out error))
            {
                Status("信号库无效：" + FirstLine(error));
                MessageBox.Show(this, error, "信号库无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _signalDb = db;
            _signalPath = path;
            _panelShadow.Clear();

            TxtSignalPath.Text = db.Name + " · " + db.Messages.Count + " 帧 / " + db.SignalCount + " 信号";
            TxtSignalPath.ToolTip = path;

            var loaded = "已载入信号库：" + db.Name + "（" + db.Messages.Count + " 帧、" + db.SignalCount + " 个信号";
            if (db.Warnings.Count > 0) loaded += "，另有 " + db.Warnings.Count + " 个信号缺位定义被跳过";
            Status(loaded + "）");

            // 已有面板时按新信号库重新解析按钮
            if (!string.IsNullOrEmpty(_panelPath)) LoadPanelFile(_panelPath);
        }

        private void PanelOption_Changed(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, ChkSeedFromRx))
            {
                // 换了取底方式就丢掉影子数据，下次发送重新取
                _panelShadow.Clear();
            }
            else if (ReferenceEquals(sender, CmbPanelChannel))
            {
                // 换通道后重新计时，避免新旧通道交错
                _panelNextDue.Clear();
            }
        }

        private void LoadPanelFile(string path)
        {
            PanelConfig config;
            string error;
            if (!PanelConfigLoader.TryLoad(path, out config, out error))
            {
                Status("控制面板配置无效：" + FirstLine(error));
                MessageBox.Show(this, error, "配置无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int resolved;
            int unresolved;
            ResolvePanelSignals(config, out resolved, out unresolved);

            _panelButtons.Clear();
            int count = PanelBuilder.Build(PanelHost, config, OnPanelPress, OnPanelRelease, _panelButtons);
            CollectPanelMessages(config);

            _panelConfig = config;
            _panelPath = path;
            BtnReloadPanel.IsEnabled = true;
            TxtPanelPath.Text = Path.GetFileName(path) + " · " + count + " 个按钮";
            TxtPanelPath.ToolTip = path;
            RefreshAllPanelVisuals();

            if (!config.IsCanvas)
            {
                Status("已载入控制面板：" + Path.GetFileName(path) + "（" + count + " 个按钮）");
                return;
            }

            if (_signalDb == null)
            {
                Status("面板已载入：" + Path.GetFileName(path) + "（" + count + " 个按钮）· 请先载入信号库，按钮才能发送");
                return;
            }

            var text = "已载入面板：" + Path.GetFileName(path) + "（" + count + " 个按钮，可用 " + resolved + " 个";
            if (unresolved > 0) text += "，未匹配信号 " + unresolved + " 个";
            Status(text + "）");
        }

        /// <summary>把面板按钮和信号库对应起来，未匹配的按钮会置灰。</summary>
        private void ResolvePanelSignals(PanelConfig config, out int resolved, out int unresolved)
        {
            resolved = 0;
            unresolved = 0;

            if (config == null || !config.IsCanvas) return;

            foreach (var item in config.Buttons)
            {
                if (item == null) continue;

                MessageDef message = null;
                SignalDef signal = null;
                if (_signalDb != null && _signalDb.TryResolve(item.FrameId, item.SignalName, out message, out signal))
                {
                    item.TargetMessage = message;
                    item.TargetSignal = signal;
                    resolved++;
                }
                else
                {
                    unresolved++;
                }
            }
        }

        private void OnPanelPress(PanelItem item)
        {
            if (item == null) return;

            // 翻转按钮：点一下就把信号翻到新状态发一帧，之后由周期帧维持
            if (item.Mode == PanelButtonMode.Toggle)
            {
                PanelSend(item, item.ToggleOn);
                return;
            }

            // 按住型：按下先按协议写 1（短按）发一帧，按住满 1s 再切成长按值 2
            PanelSend(item, true);

            if (item.TargetSignal != null && item.TargetMessage != null)
            {
                _panelHolds[item] = new PanelHold { DownTicks = Environment.TickCount64 };
            }
        }

        private void OnPanelRelease(PanelItem item)
        {
            if (item == null || item.Mode == PanelButtonMode.Toggle) return;

            PanelHold hold;
            long elapsed = 0;
            if (_panelHolds.TryGetValue(item, out hold))
            {
                elapsed = Environment.TickCount64 - hold.DownTicks;
                _panelHolds.Remove(item);
            }

            if (item.TargetSignal == null || item.TargetMessage == null)
            {
                PanelSend(item, false);
                return;
            }

            int interval = PanelInterval(item.TargetMessage);

            if (elapsed >= interval)
            {
                PanelSend(item, false, false);
            }
            else
            {
                // 短按：协议是“发一帧”，这一帧的 1 要占满一个报文周期，
                // 所以先只把影子写回 0，等满一个周期再由周期帧把 0 带出去
                PanelWrite(item, false);
                _panelNextDue[item.TargetMessage.Id] =
                    Environment.TickCount64 + Math.Max(20, interval - elapsed);
            }
        }

        private int HoldIntervalMs
        {
            get
            {
                int value;
                if (int.TryParse(TxtHoldInterval.Text, out value) && value >= 20 && value <= 5000) return value;
                return 200;
            }
        }

        /// <summary>周期帧次数：0 或空表示一直发。</summary>
        private int CycleCountLimit
        {
            get
            {
                int value;
                if (int.TryParse(TxtCycleCount.Text, out value) && value > 0) return value;
                return 0;
            }
        }

        /// <summary>
        /// 按键触发新一轮周期发送：“次数”就是本轮该帧总共发几帧（含按下这一帧）。
        /// 次数 0 表示一直发；本轮已经发满（剩余 0）后要等下一次按键才会重新开始。
        /// </summary>
        private void ArmPanelCycle(MessageDef message, bool sentOne)
        {
            if (message == null) return;

            _panelCycleStopped = false;

            int limit = CycleCountLimit;
            if (limit <= 0)
            {
                _panelRemain.Remove(message.Id);
                return;
            }

            int remain;
            if (_panelRemain.TryGetValue(message.Id, out remain) && remain > 0) return;

            _panelRemain[message.Id] = Math.Max(0, limit - (sentOne ? 1 : 0));
        }

        /// <summary>该报文的发送周期：信号库 cycle_ms，缺省用界面上的“周期 ms”。</summary>
        private int PanelInterval(MessageDef message)
        {
            int interval = message != null && message.CycleMs > 0 ? message.CycleMs : HoldIntervalMs;
            return interval < 20 ? 20 : interval;
        }

        /// <summary>收集面板用到的报文，并按需启动周期发送定时器。</summary>
        private void CollectPanelMessages(PanelConfig config)
        {
            _panelMessages.Clear();
            _panelNextDue.Clear();
            _panelHolds.Clear();

            if (config != null && config.IsCanvas)
            {
                var seen = new HashSet<uint>();
                foreach (var item in config.Buttons)
                {
                    if (item == null || item.TargetMessage == null) continue;
                    if (!seen.Add(item.TargetMessage.Id)) continue;
                    _panelMessages.Add(item.TargetMessage);
                }
            }

            EnsurePanelCycleTimer();
        }

        private void EnsurePanelCycleTimer()
        {
            if (_panelCycleTimer != null) return;

            _panelCycleTimer = new DispatcherTimer();
            _panelCycleTimer.Interval = TimeSpan.FromMilliseconds(20);
            _panelCycleTimer.Tick += PanelCycleTick;
            _panelCycleTimer.Start();
        }

        /// <summary>周期帧：按住期间一定要持续发；空闲时是否常发由“发送方式”决定，次数用完即停。</summary>
        private void PanelCycleTick(object sender, EventArgs e)
        {
            if (_panelMessages.Count == 0) return;
            if (_panelCycleStopped) return;

            var device = _device;
            if (device == null || !device.IsOpen) return;

            long now = Environment.TickCount64;

            // 按住满 1s 的按钮先把值切成长按值 2
            UpgradeLongHolds(now);

            bool idlePeriodic = CmbHoldMode != null && CmbHoldMode.SelectedIndex == 1;

            foreach (var message in _panelMessages)
            {
                int remain;
                bool limited = _panelRemain.TryGetValue(message.Id, out remain);
                if (limited && remain <= 0) continue;

                // 次数本轮还没发完，就按周期接着发；否则只有“周期发送”或按住时才发
                if (!limited && !idlePeriodic && !IsHeldMessage(message)) continue;

                long due;
                if (_panelNextDue.TryGetValue(message.Id, out due) && now < due) continue;

                _panelNextDue[message.Id] = now + PanelInterval(message);

                var payload = GetPanelShadow(message);
                var frame = BuildPanelFrame(message, payload, message.Id > 0x7FF);

                // 周期帧不回显、不录制，避免刷屏；按键状态变化时那一帧才回显和录制
                if (!TransmitFrame(frame, false, FrameSource.Manual, false)) continue;

                // 发满“次数”就停在这一轮：保留计数 0，等下次按键重新开始
                if (limited) _panelRemain[message.Id] = Math.Max(0, remain - 1);
            }
        }

        /// <summary>手动停止周期帧（下次按键会自动恢复）。</summary>
        private void BtnPanelStop_Click(object sender, RoutedEventArgs e)
        {
            _panelCycleStopped = true;
            _panelNextDue.Clear();
            _panelRemain.Clear();
            Status("已停止面板周期发送：再按任意按钮，或点“开始”即可恢复");
        }

        /// <summary>恢复周期帧（不改变当前信号值）。</summary>
        private void BtnPanelStart_Click(object sender, RoutedEventArgs e)
        {
            _panelCycleStopped = false;
            _panelNextDue.Clear();
            _panelRemain.Clear();
            Status("已恢复面板周期发送（" + _panelMessages.Count + " 帧）");
        }

        /// <summary>复位：把面板用到的报文全部清零并各发一帧。</summary>
        private void BtnPanelReset_Click(object sender, RoutedEventArgs e)
        {
            if (_panelMessages.Count == 0)
            {
                Status("还没有载入面板");
                return;
            }

            var device = _device;
            if (device == null || !device.IsOpen)
            {
                Status("请先在上方设备栏点击 Attach 连接设备");
                return;
            }

            _panelHolds.Clear();

            int sent = 0;
            foreach (var message in _panelMessages)
            {
                var payload = GetPanelShadow(message);
                Array.Clear(payload, 0, payload.Length);

                var frame = BuildPanelFrame(message, payload, message.Id > 0x7FF);
                if (TransmitFrame(frame, true, FrameSource.Manual))
                {
                    sent++;
                    ArmPanelCycle(message, true);
                }
            }

            Status("已复位：面板报文全部清零，发送 " + sent + " 帧");
            RefreshAllPanelVisuals();
        }

        /// <summary>把当前所有面板报文的状态存成 panel_state.json。</summary>
        private void BtnPanelSaveState_Click(object sender, RoutedEventArgs e)
        {
            if (_panelMessages.Count == 0)
            {
                Status("还没有载入面板");
                return;
            }

            var state = new PanelStateFile();
            state.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            state.Panel = string.IsNullOrEmpty(_panelPath) ? string.Empty : Path.GetFileName(_panelPath);

            foreach (var message in _panelMessages)
            {
                var payload = GetPanelShadow(message);
                state.Frames.Add(new PanelStateFrame
                {
                    Id = message.IdText,
                    Data = SignalCodec.ToHexText(payload)
                });
            }

            try
            {
                File.WriteAllText(PanelStatePath, JsonSerializer.Serialize(state, JsonIndented), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Status("保存面板状态失败：" + ex.Message);
                return;
            }

            Status("已保存面板状态：" + state.Frames.Count + " 帧 → panel_state.json");
        }

        /// <summary>读取 panel_state.json，把状态写回影子数据并各发一帧。</summary>
        private void BtnPanelLoadState_Click(object sender, RoutedEventArgs e)
        {
            if (_panelMessages.Count == 0)
            {
                Status("还没有载入面板");
                return;
            }

            if (!File.Exists(PanelStatePath))
            {
                Status("没有找到 panel_state.json：先点“保存状态”存一份");
                return;
            }

            PanelStateFile state;
            try
            {
                state = JsonSerializer.Deserialize<PanelStateFile>(File.ReadAllText(PanelStatePath));
            }
            catch (Exception ex)
            {
                Status("面板状态读取失败：" + ex.Message);
                return;
            }

            if (state == null || state.Frames == null || state.Frames.Count == 0)
            {
                Status("panel_state.json 里没有帧数据");
                return;
            }

            var device = _device;
            bool canSend = device != null && device.IsOpen;

            _panelHolds.Clear();

            int applied = 0;
            foreach (var saved in state.Frames)
            {
                uint id;
                if (!SignalDatabaseLoader.TryParseHex(saved.Id, out id)) continue;

                MessageDef message = null;
                foreach (var candidate in _panelMessages)
                {
                    if (candidate.Id == id) { message = candidate; break; }
                }
                if (message == null) continue;

                byte[] payload;
                if (!TryParseHexBytes(saved.Data, out payload)) continue;

                var shadow = GetPanelShadow(message);
                Array.Clear(shadow, 0, shadow.Length);
                Array.Copy(payload, shadow, Math.Min(payload.Length, shadow.Length));

                if (canSend)
                {
                    TransmitFrame(BuildPanelFrame(message, shadow, message.Id > 0x7FF), true, FrameSource.Manual);
                }
                applied++;
            }

            RefreshAllPanelVisuals();
            Status("已载入面板状态：" + applied + " 帧"
                   + (canSend ? "，已各发一帧" : "（未 Attach，只更新了界面状态）"));
        }

        private static bool TryParseHexBytes(string text, out byte[] bytes)
        {
            bytes = new byte[0];
            if (string.IsNullOrWhiteSpace(text)) return false;

            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<byte>(parts.Length);
            foreach (var part in parts)
            {
                byte value;
                if (!byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return false;
                list.Add(value);
            }

            bytes = list.ToArray();
            return true;
        }

        /// <summary>按住满 1s：把值从 1 换成信号表里的“长按”值（通常 2）并立即发一帧。</summary>
        private void UpgradeLongHolds(long now)
        {
            if (_panelHolds.Count == 0) return;

            foreach (var pair in _panelHolds)
            {
                var hold = pair.Value;
                if (hold.LongSent) continue;
                if (now - hold.DownTicks < PanelLongPressMs) continue;

                var item = pair.Key;
                if (item.TargetSignal == null || item.TargetMessage == null) continue;

                double longValue;
                if (!TryGetLongValue(item.TargetSignal, out longValue)) continue;

                hold.LongSent = true;
                PanelSend(item, longValue);
            }
        }

        /// <summary>信号状态表里带“长按”的那个值（例如 2=ON1-长按≥1s）。</summary>
        private static bool TryGetLongValue(SignalDef signal, out double physical)
        {
            physical = 0;
            if (signal == null || signal.Values == null) return false;

            foreach (var pair in signal.Values)
            {
                var text = pair.Value;
                if (string.IsNullOrEmpty(text)) continue;
                if (text.IndexOf("长按", StringComparison.Ordinal) < 0) continue;
                if (text.IndexOf("等同", StringComparison.Ordinal) >= 0) continue;

                physical = SignalCodec.RawToPhysical(signal, pair.Key);
                return true;
            }

            return false;
        }

        /// <summary>这一帧上是否有按钮正被按住。</summary>
        private bool IsHeldMessage(MessageDef message)
        {
            if (_panelHolds.Count == 0) return false;

            foreach (var pair in _panelHolds)
            {
                var msg = pair.Key.TargetMessage;
                if (msg != null && msg.Id == message.Id) return true;
            }

            return false;
        }

        private CanFrame BuildPanelFrame(MessageDef message, byte[] payload, bool extended)
        {
            return new CanFrame
            {
                Time = DateTime.Now,
                Channel = (uint)CmbPanelChannel.SelectedIndex,
                Dir = "TX",
                Extended = extended,
                Remote = false,
                Id = message.Id,
                Data = (byte[])payload.Clone(),
                Dlc = message.Dlc
            };
        }

        /// <summary>取该报文的影子数据；首次使用时按设置从最新接收帧取底。</summary>
        private byte[] GetPanelShadow(MessageDef message)
        {
            byte[] payload;
            if (_panelShadow.TryGetValue(message.Id, out payload) && payload != null && payload.Length == message.Dlc)
            {
                return payload;
            }

            payload = new byte[message.Dlc];

            if (ChkSeedFromRx.IsChecked == true)
            {
                for (int i = _rxBuffer.Count - 1; i >= 0; i--)
                {
                    var frame = _rxBuffer[i];
                    if (frame.Id != message.Id || frame.Data == null) continue;

                    Array.Copy(frame.Data, payload, Math.Min(message.Dlc, frame.Data.Length));
                    break;
                }
            }

            _panelShadow[message.Id] = payload;
            return payload;
        }

        /// <summary>按影子数据把某个按钮的“当前值”刷新到界面上。</summary>
        private void RefreshPanelVisual(PanelItem item)
        {
            if (item == null || item.TargetSignal == null || item.TargetMessage == null) return;

            Button button;
            if (!_panelButtons.TryGetValue(item, out button)) return;

            byte[] payload;
            if (!_panelShadow.TryGetValue(item.TargetMessage.Id, out payload) || payload == null)
            {
                PanelBuilder.ShowValue(button, item, item.OffValue);
                return;
            }

            long raw = SignalCodec.Decode(payload, item.TargetSignal);
            PanelBuilder.ShowValue(button, item, SignalCodec.RawToPhysical(item.TargetSignal, raw));
        }

        /// <summary>刷新所有按钮的当前值显示（复位、载入状态、重新载入面板后用）。</summary>
        private void RefreshAllPanelVisuals()
        {
            var config = _panelConfig;
            if (config == null || !config.IsCanvas) return;

            foreach (var item in config.Buttons) RefreshPanelVisual(item);
        }

        /// <summary>按下 / 松开（或翻转）时写入信号并立即发送一帧。</summary>
        private void PanelSend(PanelItem item, bool on, bool armCycle = true)
        {
            if (item == null) return;
            PanelSend(item, on ? item.OnValue : item.OffValue, true, armCycle);
        }

        /// <summary>写入指定物理值并发送一帧。</summary>
        private void PanelSend(PanelItem item, double physical)
        {
            if (item == null) return;
            PanelSend(item, physical, true, true);
        }

        /// <summary>只把值写进影子数据，不发帧（等周期帧带出去）。</summary>
        private void PanelWrite(PanelItem item, bool on)
        {
            if (item == null) return;
            PanelSend(item, on ? item.OnValue : item.OffValue, false, false);
        }

        private void PanelSend(PanelItem item, double physical, bool transmit, bool armCycle)
        {
            if (item == null) return;

            var device = _device;
            if (device == null || !device.IsOpen)
            {
                Status("请先在上方设备栏点击 Attach 连接设备");
                return;
            }

            // 旧分组格式：固定字节直接发送
            if (item.TargetSignal == null || item.TargetMessage == null)
            {
                if (!transmit || item.Payload == null) return;

                var legacy = new CanFrame
                {
                    Time = DateTime.Now,
                    Channel = item.ChannelIndex,
                    Dir = "TX",
                    Extended = item.IsExtended,
                    Remote = false,
                    Id = item.FrameId,
                    Data = (byte[])item.Payload.Clone(),
                    Dlc = item.Payload.Length
                };

                if (TransmitFrame(legacy, true, FrameSource.Manual))
                {
                    Status("已发送 " + item.Label + " · " + PanelBuilder.DescribeFrame(item));
                }
                return;
            }

            var signal = item.TargetSignal;
            var message = item.TargetMessage;
            long raw = SignalCodec.PhysicalToRaw(signal, physical);

            var payload = GetPanelShadow(message);
            SignalCodec.Encode(payload, signal, raw);

            // 把当前值显示回按钮上（高亮 + 数值）
            RefreshPanelVisual(item);

            if (!transmit) return;

            var frame = BuildPanelFrame(message, payload, item.IsExtended);

            if (TransmitFrame(frame, true, FrameSource.Manual))
            {
                // 状态变化这一帧已经发出，下一周期从此刻重新计时，并按“次数”重新计数
                _panelNextDue[message.Id] = Environment.TickCount64 + PanelInterval(message);
                if (armCycle) ArmPanelCycle(message, true);

                Status("面板发送 " + item.Label + " · " + signal.Name + "=" + raw +
                       "（" + physical.ToString("0.###") + "）· " + message.IdText + " " + SignalCodec.ToHexText(payload));
            }
        }

        // ---------------- 解析工具 ----------------

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            int index = text.IndexOfAny(new[] { '\r', '\n' });
            return index < 0 ? text : text.Substring(0, index);
        }

        private static bool TryParseHexUInt(string text, out uint value)
        {
            value = 0;
            var content = (text ?? string.Empty).Trim();
            if (content.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) content = content.Substring(2);
            if (content.Length == 0) return false;
            return uint.TryParse(content, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseId(string text, out uint id, out string error)
        {
            id = 0;
            error = null;

            var content = (text ?? string.Empty).Trim();
            if (content.Length == 0)
            {
                error = "ID 不能为空";
                return false;
            }
            if (content.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) content = content.Substring(2);

            if (!uint.TryParse(content, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id))
            {
                error = "ID 必须是十六进制（例如 123 或 0x123）";
                return false;
            }
            return true;
        }

        private static bool TryParseBytes(string text, out byte[] bytes, out string error)
        {
            bytes = new byte[0];
            error = null;

            var content = (text ?? string.Empty).Replace(",", " ").Replace("-", " ").Replace("\r", " ").Replace("\n", " ").Trim();
            if (content.Length == 0) return true;

            var parts = content.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<byte>(parts.Length);

            foreach (var part in parts)
            {
                var token = part;
                if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) token = token.Substring(2);

                byte value;
                if (token.Length == 0 || token.Length > 2 ||
                    !byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                {
                    error = "无法解析字节“" + part + "”，应为两位十六进制";
                    return false;
                }
                list.Add(value);
            }

            bytes = list.ToArray();
            return true;
        }

        private static string Hex(byte[] data)
        {
            if (data == null || data.Length == 0) return string.Empty;
            var builder = new StringBuilder(data.Length * 3);
            for (int i = 0; i < data.Length; i++)
            {
                if (i > 0) builder.Append(' ');
                builder.Append(data[i].ToString("X2"));
            }
            return builder.ToString();
        }

        private void Status(string message)
        {
            TxtStatus.Text = message;
        }

        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            _flushTimer.Stop();
            StopAllSendGroups();
            if (_playbackTimer != null) _playbackTimer.Stop();
            if (_expectTimer != null) _expectTimer.Stop();
            if (_sendRecorder != null)
            {
                _sendRecorder.Dispose();
                _sendRecorder = null;
            }

            var device = _device;
            _device = null;
            if (device != null) device.Dispose();
        }
    }
}
