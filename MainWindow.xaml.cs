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
using System.Windows.Documents;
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

        /// <summary>当前 tab 页里面板涉及到的报文（开始后按各自 cycle_ms 周期发送）。</summary>
        private readonly List<MessageDef> _panelMessages = new List<MessageDef>();
        private readonly Dictionary<uint, long> _panelNextDue = new Dictionary<uint, long>();
        private DispatcherTimer _panelCycleTimer;

        /// <summary>按钮控件索引，用来刷新按钮配色。</summary>
        private readonly Dictionary<PanelItem, Button> _panelButtons = new Dictionary<PanelItem, Button>();

        /// <summary>是否处于“开始”状态：开始后当前页所有报文按周期发当前值（默认全 0）。</summary>
        private bool _panelRunning;

        /// <summary>当前 tab 页序号（单页面板恒为 0）。</summary>
        private int _panelPageIndex;

        /// <summary>正在长按的按钮 → 还要发几帧（-1 表示不限，直到再点一次）。</summary>
        private readonly Dictionary<PanelItem, int> _panelHold = new Dictionary<PanelItem, int>();

        /// <summary>toggle 按钮：值被锁存，每个周期帧都带这个值。</summary>
        private readonly HashSet<PanelItem> _panelToggle = new HashSet<PanelItem>();

        /// <summary>单次触发：还要发几帧（发满自动回 0）。</summary>
        private readonly Dictionary<PanelItem, int> _panelPulse = new Dictionary<PanelItem, int>();

        /// <summary>点击后等下一帧发送时要往下挂的按钮名（右侧帧区显示用）。</summary>
        private readonly Dictionary<uint, List<string>> _panelClickLog = new Dictionary<uint, List<string>>();

        /// <summary>全部复位：每个报文先发 5 帧全 1，再发 5 帧全 0。</summary>
        private sealed class PanelResetPlan
        {
            public int HighRemain;
            public int LowRemain;
        }

        private readonly Dictionary<uint, PanelResetPlan> _panelReset = new Dictionary<uint, PanelResetPlan>();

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

        /// <summary>面板状态文件（panel_state.json）：记录哪些按钮在周期发送（组合配置）。</summary>
        private sealed class PanelStateFile
        {
            public string SavedAt { get; set; }
            public string Panel { get; set; }
            public List<PanelStateItem> Items { get; set; } = new List<PanelStateItem>();
        }

        /// <summary>一个被保存的按钮：报文 ID + 信号名 + 触发类型（hold / toggle）+ 长按剩余帧数。</summary>
        private sealed class PanelStateItem
        {
            public string Label { get; set; }
            public string CanId { get; set; }
            public string Signal { get; set; }
            public string Mode { get; set; }
            public int Remain { get; set; }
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
            InitDiagnostics();

            _expectTimer = new DispatcherTimer();
            _expectTimer.Interval = TimeSpan.FromMilliseconds(100);
            _expectTimer.Tick += (s, e) => EvaluateExpectations();
            _expectTimer.Start();

            Closing += MainWindow_Closing;

            InitCalibrationPage();
            TryAutoLoadPanelFiles();
        }

        /// <summary>
        /// 启动时自动载入程序目录里的固定文件名：panel.json + signal.json。
        /// 找不到固定名时退一步：面板取目录里唯一的 *.panel.json，信号库优先取与面板同名的 X.signals.json。
        /// 两者都没有就只是提示手动载入，不弹窗。
        /// </summary>
        private void TryAutoLoadPanelFiles()
        {
            string dir = AppContext.BaseDirectory;

            string panelPath = ResolveAutoFile(dir, "panel.json", "*.panel.json");
            string signalPath = null;

            if (panelPath != null)
            {
                string baseName = Path.GetFileName(panelPath);
                if (baseName.EndsWith(".panel.json", StringComparison.OrdinalIgnoreCase))
                {
                    baseName = baseName.Substring(0, baseName.Length - ".panel.json".Length);
                }
                else
                {
                    baseName = Path.GetFileNameWithoutExtension(panelPath);
                }

                foreach (var candidate in new[] { baseName + ".signals.json", baseName + ".signal.json" })
                {
                    string path = Path.Combine(dir, candidate);
                    if (!File.Exists(path)) continue;
                    signalPath = path;
                    break;
                }
            }

            if (signalPath == null) signalPath = ResolveAutoFile(dir, "signal.json", "*.signals.json");

            if (panelPath == null && signalPath == null)
            {
                Status("提示：程序目录下没有 panel.json / signal.json，可手动点“载入面板…”和“载入信号库…”");
                return;
            }

            string signalName = null;

            if (signalPath != null)
            {
                string source;
                SignalDatabase db;
                string error;

                if (TryLoadSignalDatabase(signalPath, out source, out db, out error))
                {
                    _signalDb = db;
                    _signalPath = signalPath;
                    signalName = Path.GetFileName(signalPath);
                    TxtSignalPath.Text = db.Name + " · " + db.Messages.Count + " 帧 / " + db.SignalCount + " 信号";
                    TxtSignalPath.ToolTip = source;
                }
                else
                {
                    Status("信号库自动载入失败：" + FirstLine(error ?? string.Empty) + "（可手动点“载入信号库…”）");
                }
            }

            if (panelPath == null) return;

            LoadPanelFile(panelPath);

            Status(signalName == null
                ? "已自动载入面板：" + Path.GetFileName(panelPath) + "（信号库未载入，按钮可能置灰）"
                : "已自动载入：" + Path.GetFileName(panelPath) + " + " + signalName);
        }

        /// <summary>优先用固定文件名；否则只在目录里唯一匹配时才用（避免选错文件）。</summary>
        private static string ResolveAutoFile(string dir, string exactName, string pattern)
        {
            string exact = Path.Combine(dir, exactName);
            if (File.Exists(exact)) return exact;

            var files = Directory.GetFiles(dir, pattern);
            return files.Length == 1 ? files[0] : null;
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

            CmbCalChannel.ItemsSource = options;
            if (options.Count > 0) CmbCalChannel.SelectedIndex = 0;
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

            // 快照只对“全部帧”有意义：合并同 ID / 只显示变化 时列表不是逐帧流水，快照会失真
            if (CmbTraceMode.SelectedIndex != 0)
            {
                Status("该显示模式下不提供快照：切回“全部帧”后再点某条报文");
                return;
            }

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
                ? "电脑端软件过滤（不影响硬件滤波）：ID 按报文原值直接写十六进制，右对齐，0x 可省略。逗号=或，X=通配一位，a~b=范围。"
                : "软件过滤：" + filter.RuleCount + " 条规则，点“启用”后生效";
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
            // 离开“全部帧”时快照已经没有参考价值，顺手关掉
            if (CmbTraceMode.SelectedIndex != 0) CloseSnapshot();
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
            dialog.Filter = "面板 / vs3 工程|*.json;*.vs3|JSON 配置文件|*.json|Vehicle Spy 3 工程|*.vs3|所有文件|*.*";
            if (dialog.ShowDialog(this) != true) return;

            if (IsVs3(dialog.FileName))
            {
                LoadVs3Panel(dialog.FileName);
                return;
            }

            LoadPanelFile(dialog.FileName);
        }

        /// <summary>
        /// 刷新界面：把磁盘上的面板和信号库 JSON 重新读一遍，按最新内容重建按钮、重新绑定信号。
        /// 两者缺一不可——只有面板没有信号库，按钮全是灰的；只有信号库没有面板，没有界面可刷。
        /// </summary>
        private void BtnReloadPanel_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_panelPath) || string.IsNullOrEmpty(_signalPath))
            {
                Status("刷新需要面板和信号库都先载入：请点“载入面板…”和“载入信号库…”");
                return;
            }

            SignalDatabase db;
            string source;
            string error;
            if (!TryLoadSignalDatabase(_signalPath, out source, out db, out error))
            {
                Status("信号库刷新失败：" + FirstLine(error));
                return;
            }

            _signalDb = db;
            TxtSignalPath.Text = db.Name + " · " + db.Messages.Count + " 帧 / " + db.SignalCount + " 信号";
            TxtSignalPath.ToolTip = source;

            _panelShadow.Clear();

            LoadPanelFile(_panelPath);
            Status("已刷新（面板 + 信号库）：" + TxtPanelPath.Text);
        }

        private void BtnLoadSignals_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog();
            dialog.Filter = "信号库 / 协议矩阵|*.json;*.xlsx|信号库 JSON|*.json|协议矩阵 Excel|*.xlsx|所有文件|*.*";
            if (dialog.ShowDialog(this) != true) return;

            LoadSignalFile(dialog.FileName);
        }

        private static bool IsVs3(string path)
        {
            return string.Equals(Path.GetExtension(path), ".vs3", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 读信号库：json 直接读；协议矩阵 xlsx 先转成同名 xxx.signals.json 再读。
        /// sourcePath 是真正被读取的 json（xlsx 时会指向生成的文件）。
        /// </summary>
        private static bool TryLoadSignalDatabase(string path, out string sourcePath, out SignalDatabase db, out string error)
        {
            sourcePath = path;
            db = null;
            error = null;

            if (XlsxSignalImporter.IsProtocolWorkbook(path))
            {
                string generated;
                if (!XlsxSignalImporter.Import(path, out generated, out error)) return false;
                sourcePath = generated;
            }

            return SignalDatabaseLoader.TryLoad(sourcePath, out db, out error);
        }

        /// <summary>
        /// 选 vs3 工程：只导出面板（每 Dialog 一页）并刷新界面。
        /// 信号库不从这里来——信号定义以协议矩阵导出的 signal.json 为准。
        /// </summary>
        private void LoadVs3Panel(string path)
        {
            string panelPath;
            string error;

            if (!Vs3Importer.ImportPanel(path, out panelPath, out error))
            {
                Status("vs3 面板导入失败：" + FirstLine(error ?? string.Empty));
                MessageBox.Show(this, error, "vs3 面板导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            LoadPanelFile(panelPath);

            int pages = _panelConfig == null || _panelConfig.Pages == null ? 0 : _panelConfig.Pages.Count;
            Status(_signalDb == null
                ? "已导入 vs3 面板（" + pages + " 页）· 还没有信号库，按钮需载入 signal.json 后才可用"
                : "已导入 vs3 面板（" + pages + " 页），已按当前信号库完成绑定");
        }

        private void LoadSignalFile(string path)
        {
            SignalDatabase db;
            string source;
            string error;
            if (!TryLoadSignalDatabase(path, out source, out db, out error))
            {
                Status("信号库无效：" + FirstLine(error));
                MessageBox.Show(this, error, "信号库无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _signalDb = db;
            _signalPath = path;
            _panelShadow.Clear();
            BtnReloadPanel.IsEnabled = !string.IsNullOrEmpty(_panelPath);

            TxtSignalPath.Text = db.Name + " · " + db.Messages.Count + " 帧 / " + db.SignalCount + " 信号";
            TxtSignalPath.ToolTip = source;

            var loaded = "已载入信号库：" + db.Name + "（" + db.Messages.Count + " 帧、" + db.SignalCount + " 个信号";
            if (db.Warnings.Count > 0) loaded += "，另有 " + db.Warnings.Count + " 个信号缺位定义被跳过";
            loaded += "）";
            if (!string.Equals(source, path, StringComparison.OrdinalIgnoreCase))
            {
                loaded += "· 已由协议表生成本地 " + Path.GetFileName(source);
            }

            Status(loaded);

            // 已有面板时按新信号库重新解析按钮
            if (!string.IsNullOrEmpty(_panelPath)) LoadPanelFile(_panelPath);
        }

        private void PanelOption_Changed(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, CmbPanelChannel))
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
            int count = PanelBuilder.Build(PanelHost, config, OnPanelClick, _panelButtons, OnPanelPageChanged);

            _panelConfig = config;
            _panelPath = path;
            _panelPageIndex = 0;
            _panelRunning = false;
            _panelHold.Clear();
            _panelToggle.Clear();
            _panelPulse.Clear();
            _panelReset.Clear();
            _panelNextDue.Clear();
            ClearPanelFrameDisplay();
            RebuildCurrentPageMessages();

            BtnReloadPanel.IsEnabled = !string.IsNullOrEmpty(_signalPath);
            TxtPanelPath.Text = Path.GetFileName(path) + " · " + count + " 个按钮";
            TxtPanelPath.ToolTip = path;
            UpdatePanelPauseButton();
            ApplyPanelVisuals();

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

        /// <summary>
        /// 点击按钮：按“发送方式”启动这个按钮的发送任务。
        /// 单次 = 立即发一帧，然后按周期补发到“次数”用完；周期 = 一直发，再点一次停。
        /// 同一个报文的多个按钮合并成一帧发出，不会每个按钮各发一帧。
        /// </summary>
        private void OnPanelClick(PanelItem item)
        {
            if (item == null) return;

            var device = _device;

            // 旧式固定字节按钮（vs3 的 TxButton、分组格式）：点一下发一帧
            if (item.TargetSignal == null || item.TargetMessage == null)
            {
                if (device == null || !device.IsOpen)
                {
                    Status("请先在上方设备栏点击 Attach 连接设备");
                    return;
                }

                if (item.Payload == null) return;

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

            if (device == null || !device.IsOpen)
            {
                Status("请先在上方设备栏点击 Attach 连接设备");
                return;
            }

            if (!_panelRunning)
            {
                Status("请先点“开始”：开始后当前页所有报文才按周期发送");
                return;
            }

            if (item.Mode == PanelButtonMode.Toggle)
            {
                if (_panelToggle.Remove(item))
                {
                    Status("已取消锁存：" + item.Label + "（该位回到 " + item.OffValue.ToString("0.###") + "）");
                }
                else
                {
                    _panelToggle.Add(item);
                    Status("已锁存：" + item.Label + " = " + item.OnValue.ToString("0.###") + "（再点一次取消）");
                }

                AddPanelClickLog(item);
                ApplyPanelVisuals();
                return;
            }

            if (IsHoldButton(item))
            {
                if (_panelHold.Remove(item))
                {
                    Status("已松开：" + item.Label + "（该位回到 " + item.OffValue.ToString("0.###") + "）");
                }
                else
                {
                    int frames = HoldFrames;
                    _panelHold[item] = frames;
                    Status("长按置位：" + item.Label + " = " + item.OnValue.ToString("0.###")
                           + (frames < 0 ? "（不限帧数，再点一次松开）" : "（发 " + frames + " 帧后自动弹起）"));
                }

                AddPanelClickLog(item);
                ApplyPanelVisuals();
                return;
            }

            // 单次：从该报文下一个周期帧开始置位，发满“单次帧数”后自动回 0
            int single = SingleFrames;
            _panelPulse[item] = single;
            AddPanelClickLog(item);
            Status("单次触发：" + item.Label + "（置位 " + single + " 帧后自动回 0）");
        }

        /// <summary>记下这次点击，等该报文下一帧发出时在右侧挂一条 5 秒的日志。</summary>
        private void AddPanelClickLog(PanelItem item)
        {
            if (item == null || item.TargetMessage == null) return;

            List<string> labels;
            if (!_panelClickLog.TryGetValue(item.TargetMessage.Id, out labels))
            {
                labels = new List<string>();
                _panelClickLog[item.TargetMessage.Id] = labels;
            }

            labels.Add(item.Label);
        }

        /// <summary>该报文的发送周期：信号库里写的 cycle_ms，没写就按 200ms。</summary>
        private static int PanelInterval(MessageDef message)
        {
            int interval = message != null && message.CycleMs > 0 ? message.CycleMs : 200;
            return interval < 20 ? 20 : interval;
        }

        /// <summary>单次触发持续几个周期帧：1 / 3 / 5。</summary>
        private int SingleFrames
        {
            get
            {
                int index = CmbSingleFrames == null ? 0 : CmbSingleFrames.SelectedIndex;
                return index == 1 ? 3 : index == 2 ? 5 : 1;
            }
        }

        /// <summary>长按一次持续几个周期帧：100~500，或 -1 表示不限（一直发到再点一次）。</summary>
        private int HoldFrames
        {
            get
            {
                int index = CmbHoldFrames == null ? 0 : CmbHoldFrames.SelectedIndex;
                if (index < 0) return 100;
                if (index >= 5) return -1;
                return (index + 1) * 100;
            }
        }

        /// <summary>
        /// 长按按钮：on_value 本身就是信号表里的“长按值”（一般 2）。
        /// 短按（on_value = 1）走单次脉冲，长按一直置位到再点一次。
        /// </summary>
        private static bool IsHoldButton(PanelItem item)
        {
            if (item == null || item.Mode == PanelButtonMode.Toggle) return false;

            double longValue;
            if (TryGetLongValue(item.TargetSignal, out longValue) && Math.Abs(item.OnValue - longValue) < 1e-9) return true;

            return item.OnValue > 1.5;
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

        /// <summary>当前 tab 页里的按钮（单页面板就是整个面板）。</summary>
        private IList<PanelItem> CurrentPageItems()
        {
            var config = _panelConfig;
            if (config == null) return new List<PanelItem>();
            if (!config.HasPages) return config.Buttons ?? new List<PanelItem>();

            if (_panelPageIndex < 0 || _panelPageIndex >= config.Pages.Count) return new List<PanelItem>();

            var page = config.Pages[_panelPageIndex];
            return page == null || page.Buttons == null ? new List<PanelItem>() : page.Buttons;
        }

        /// <summary>按各报文周期发一帧：复位期间发全 1 / 全 0，平时按 长按 / toggle / 单次脉冲 组装。</summary>
        private void SendPanelFrame(MessageDef message, PanelResetPlan reset)
        {
            if (message == null) return;

            var payload = GetPanelShadow(message);
            BuildPanelPayload(message, payload, reset);

            var frame = BuildPanelFrame(message, payload, message.Id > 0x7FF);

            // 平时周期帧不回显、不录制，避免刷屏；复位帧才回显录制
            if (!TransmitFrame(frame, reset != null, FrameSource.Manual, reset != null)) return;

            _panelNextDue[message.Id] = Environment.TickCount64 + PanelInterval(message);

            AdvancePanelTriggers(message);
            ShowPanelFrame(message, payload);
            AppendPanelClickRows(message, payload);
        }

        /// <summary>一帧发完，把单次 / 长按的剩余帧数减 1，减到 0 自动弹起回 0。</summary>
        private void AdvancePanelTriggers(MessageDef message)
        {
            bool changed = false;

            foreach (var pair in new List<KeyValuePair<PanelItem, int>>(_panelPulse))
            {
                var target = pair.Key.TargetMessage;
                if (target == null || target.Id != message.Id) continue;

                if (pair.Value <= 1)
                {
                    _panelPulse.Remove(pair.Key);
                    changed = true;
                }
                else
                {
                    _panelPulse[pair.Key] = pair.Value - 1;
                }
            }

            foreach (var pair in new List<KeyValuePair<PanelItem, int>>(_panelHold))
            {
                var target = pair.Key.TargetMessage;
                if (target == null || target.Id != message.Id) continue;
                if (pair.Value < 0) continue; // 不限帧数

                if (pair.Value <= 1)
                {
                    _panelHold.Remove(pair.Key);
                    changed = true;
                }
                else
                {
                    _panelHold[pair.Key] = pair.Value - 1;
                }
            }

            if (changed) ApplyPanelVisuals();
        }

        /// <summary>把这次点击的事件行挂在该 ID 卡片下面（5 秒后消失）。</summary>
        private void AppendPanelClickRows(MessageDef message, byte[] payload)
        {
            List<string> labels;
            if (!_panelClickLog.TryGetValue(message.Id, out labels) || labels.Count == 0) return;

            PanelFrameCard card;
            if (!_frameCards.TryGetValue(message.Id, out card))
            {
                labels.Clear();
                return;
            }

            long now = Environment.TickCount64;
            foreach (var label in labels)
            {
                var row = CreateFrameRow(label, payload);
                card.Children.Children.Add(row);
                _frameRows.Add(new PanelFrameRow { Card = card, Row = row, ExpireTicks = now + FrameTransientMs });
            }

            labels.Clear();
            PlaceFrameCard(card, true, true);
        }

        /// <summary>
        /// 组装一帧：复位期间整帧全 1 / 全 0；平时按信号归并，优先级 单次脉冲 &gt; 长按 &gt; toggle &gt; 空闲(0)。
        /// 同一个信号可能被多个按钮共用（短按/长按），必须归并后再写，否则后面的按钮会把值清 0。
        /// </summary>
        private void BuildPanelPayload(MessageDef message, byte[] payload, PanelResetPlan reset)
        {
            if (payload == null) return;

            if (reset != null)
            {
                byte value = reset.HighRemain > 0 ? (byte)0xFF : (byte)0x00;
                for (int i = 0; i < payload.Length; i++) payload[i] = value;
                return;
            }

            var chosen = new Dictionary<SignalDef, PanelItem>();
            var rank = new Dictionary<SignalDef, int>();

            foreach (var item in CurrentPageItems())
            {
                if (item == null || item.TargetSignal == null || item.TargetMessage == null) continue;
                if (item.TargetMessage.Id != message.Id) continue;

                int itemRank = _panelPulse.ContainsKey(item) ? 3
                    : _panelHold.ContainsKey(item) ? 2
                    : _panelToggle.Contains(item) ? 1
                    : 0;

                int existingRank;
                if (!rank.TryGetValue(item.TargetSignal, out existingRank) || itemRank > existingRank)
                {
                    rank[item.TargetSignal] = itemRank;
                    chosen[item.TargetSignal] = item;
                }
            }

            foreach (var pair in chosen)
            {
                bool on = rank[pair.Key] > 0;
                long raw = SignalCodec.PhysicalToRaw(pair.Key, on ? pair.Value.OnValue : pair.Value.OffValue);
                SignalCodec.Encode(payload, pair.Key, raw);
            }
        }

        /// <summary>按 长按按下 状态刷新按钮配色（按下时淡蓝）。</summary>
        private void ApplyPanelVisuals()
        {
            var config = _panelConfig;
            if (config == null) return;

            foreach (var item in config.Buttons)
            {
                Button button;
                if (!_panelButtons.TryGetValue(item, out button)) continue;

                var state = _panelHold.ContainsKey(item)
                    ? PanelBuilder.PanelButtonState.CycleRunning
                    : PanelBuilder.PanelButtonState.Idle;

                PanelBuilder.ApplyState(button, item, state);
            }
        }

        // ---------------- 右侧“正在发送的帧” ----------------

        /// <summary>单次触发的帧在右侧保留多久（毫秒）。</summary>
        private const int FrameTransientMs = 5000;

        private static readonly Brush FrameCardBorderCycle = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
        private static readonly Brush FrameCardBorderSingle = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
        private static readonly Brush FrameZeroForeground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
        private static readonly Brush FrameModifiedForeground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
        private static readonly Brush FrameModifiedBackground = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));

        private sealed class PanelFrameCard
        {
            public uint Id;
            public Border Root;
            public TextBlock Caption;
            public TextBlock Data;
            public StackPanel Children;

            /// <summary>0 = 常驻（正在发送非 0 数据）；否则到这个时刻后移除。</summary>
            public long TransientUntil;
        }

        private sealed class PanelFrameRow
        {
            public PanelFrameCard Card;
            public FrameworkElement Row;
            public long ExpireTicks;
        }

        private readonly Dictionary<uint, PanelFrameCard> _frameCards = new Dictionary<uint, PanelFrameCard>();
        private readonly List<PanelFrameRow> _frameRows = new List<PanelFrameRow>();
        private DispatcherTimer _frameExpireTimer;

        /// <summary>
        /// 刷新右侧帧显示：周期帧常驻并实时更新数据；单次帧挂在该 ID 卡片下面，5 秒后消失。
        /// </summary>
        /// <summary>
        /// 刷新右侧帧显示：有非 0 数据（或按钮在按/锁存/脉冲）的 ID 常驻在最上面；
        /// 回到全 0 后再保留 5 秒消失，避免开始后一屏全是 0 卡片。
        /// </summary>
        private void ShowPanelFrame(MessageDef message, byte[] payload)
        {
            if (message == null || payload == null || PanelFrameHost == null) return;

            EnsureFrameExpireTimer();

            PanelFrameCard card;
            if (!_frameCards.TryGetValue(message.Id, out card))
            {
                card = CreateFrameCard(message);
                _frameCards[message.Id] = card;
            }

            long now = Environment.TickCount64;
            bool pinned = _panelRunning || HasActiveState(message);

            card.Caption.Text = (pinned ? "发送中 · " : "空闲 · ") + message.Name;
            SetFrameData(card.Data, payload);

            if (pinned)
            {
                bool wasTransient = card.TransientUntil != 0;
                card.Root.BorderBrush = FrameCardBorderCycle;
                card.TransientUntil = 0;
                PlaceFrameCard(card, true, wasTransient);
                return;
            }

            if (!PanelFrameHost.Children.Contains(card.Root)) return;

            card.Root.BorderBrush = FrameCardBorderSingle;
            card.TransientUntil = now + FrameTransientMs;
        }

        /// <summary>这一帧上是否有按钮处于长按 / 锁存 / 待发脉冲状态。</summary>
        private bool HasActiveState(MessageDef message)
        {
            foreach (var item in CurrentPageItems())
            {
                if (item == null || item.TargetMessage == null) continue;
                if (item.TargetMessage.Id != message.Id) continue;
                if (_panelHold.ContainsKey(item) || _panelToggle.Contains(item) || _panelPulse.ContainsKey(item)) return true;
            }

            return false;
        }

        /// <summary>发送中的卡片按 ID 升序固定在最上面，空闲/临时卡片追加在末尾。</summary>
        private void PlaceFrameCard(PanelFrameCard card, bool pinTop, bool force = false)
        {
            if (PanelFrameHost == null) return;

            bool existed = PanelFrameHost.Children.Contains(card.Root);
            if (existed && !pinTop && !force) return;

            PanelFrameHost.Children.Remove(card.Root);

            if (!pinTop)
            {
                PanelFrameHost.Children.Add(card.Root);
                return;
            }

            int index = 0;
            foreach (var pair in _frameCards)
            {
                if (ReferenceEquals(pair.Value, card)) continue;
                if (pair.Value.TransientUntil != 0) continue;
                if (pair.Value.Id < card.Id) index++;
            }

            if (index > PanelFrameHost.Children.Count) index = PanelFrameHost.Children.Count;
            PanelFrameHost.Children.Insert(index, card.Root);
        }

        private void EnsureFrameExpireTimer()
        {
            if (_frameExpireTimer != null) return;

            _frameExpireTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _frameExpireTimer.Tick += FrameExpireTick;
            _frameExpireTimer.Start();
        }

        private void FrameExpireTick(object sender, EventArgs e)
        {
            if (PanelFrameHost == null) return;

            long now = Environment.TickCount64;

            for (int i = _frameRows.Count - 1; i >= 0; i--)
            {
                var row = _frameRows[i];
                if (now < row.ExpireTicks) continue;

                row.Card.Children.Children.Remove(row.Row);
                _frameRows.RemoveAt(i);
            }

            foreach (var pair in new List<KeyValuePair<uint, PanelFrameCard>>(_frameCards))
            {
                var card = pair.Value;
                if (card.TransientUntil == 0 || now < card.TransientUntil) continue;

                PanelFrameHost.Children.Remove(card.Root);
                _frameCards.Remove(pair.Key);
            }
        }

        private static PanelFrameCard CreateFrameCard(MessageDef message)
        {
            var title = new TextBlock
            {
                Text = message.IdText,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            };

            var caption = new TextBlock
            {
                Text = message.Name,
                FontSize = 11,
                Foreground = FrameZeroForeground,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var data = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };

            var children = new StackPanel();

            var stack = new StackPanel();
            stack.Children.Add(title);
            stack.Children.Add(caption);
            stack.Children.Add(data);
            stack.Children.Add(children);

            var root = new Border
            {
                BorderBrush = FrameCardBorderCycle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Background = Brushes.White,
                Child = stack
            };

            return new PanelFrameCard
            {
                Id = message.Id,
                Root = root,
                Caption = caption,
                Data = data,
                Children = children
            };
        }

        /// <summary>该 ID 下面的一条点击事件行（5 秒后消失）。</summary>
        private static FrameworkElement CreateFrameRow(string label, byte[] payload)
        {
            var head = new TextBlock
            {
                Text = "↳ " + label,
                FontSize = 11,
                Foreground = FrameModifiedForeground,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var data = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            SetFrameData(data, payload);

            var stack = new StackPanel();
            stack.Children.Add(head);
            stack.Children.Add(data);

            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF9, 0xFF)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 5, 0, 0),
                Child = stack
            };
        }

        /// <summary>把数据字节写成十六进制，非 0 字节（也就是被置位的位所在字节）标蓝。</summary>
        private static void SetFrameData(TextBlock target, byte[] payload)
        {
            target.Inlines.Clear();

            for (int i = 0; i < payload.Length; i++)
            {
                var run = new Run(payload[i].ToString("X2"));

                if (payload[i] != 0)
                {
                    run.Foreground = FrameModifiedForeground;
                    run.Background = FrameModifiedBackground;
                    run.FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    run.Foreground = FrameZeroForeground;
                }

                target.Inlines.Add(run);
                if (i < payload.Length - 1) target.Inlines.Add(new Run(" "));
            }
        }

        private void ClearPanelFrameDisplay()
        {
            _frameCards.Clear();
            _frameRows.Clear();
            _panelClickLog.Clear();

            if (PanelFrameHost != null) PanelFrameHost.Children.Clear();
        }

        /// <summary>按当前 tab 页重新收集报文（该页涉及到的所有 ID）。</summary>
        private void RebuildCurrentPageMessages()
        {
            _panelMessages.Clear();

            var seen = new HashSet<uint>();
            foreach (var item in CurrentPageItems())
            {
                if (item == null || item.TargetMessage == null) continue;
                if (!seen.Add(item.TargetMessage.Id)) continue;
                _panelMessages.Add(item.TargetMessage);
            }

            EnsurePanelCycleTimer();
        }

        /// <summary>切换 tab 页：上一页停掉，新页按当前开始/停止状态重新起算（全 0）。</summary>
        private void OnPanelPageChanged(int index)
        {
            _panelPageIndex = index < 0 ? 0 : index;

            _panelHold.Clear();
            _panelToggle.Clear();
            _panelPulse.Clear();
            _panelReset.Clear();
            _panelNextDue.Clear();
            ClearPanelFrameDisplay();

            RebuildCurrentPageMessages();

            foreach (var message in _panelMessages)
            {
                var shadow = GetPanelShadow(message);
                Array.Clear(shadow, 0, shadow.Length);
            }

            ApplyPanelVisuals();

            Status("当前页 " + (_panelPageIndex + 1) + "：" + _panelMessages.Count + " 个报文 · "
                   + (_panelRunning ? "按周期发送中" : "未开始（点“开始”后发送）"));
        }

        private void EnsurePanelCycleTimer()
        {
            if (_panelCycleTimer != null) return;

            _panelCycleTimer = new DispatcherTimer();
            _panelCycleTimer.Interval = TimeSpan.FromMilliseconds(20);
            _panelCycleTimer.Tick += PanelCycleTick;
            _panelCycleTimer.Start();
        }

        /// <summary>定时器：开始状态下当前页所有报文按各自周期发；复位期间按 5 帧全 1 / 5 帧全 0 发。</summary>
        private void PanelCycleTick(object sender, EventArgs e)
        {
            if (_panelMessages.Count == 0) return;

            var device = _device;
            if (device == null || !device.IsOpen) return;

            long now = Environment.TickCount64;

            foreach (var message in _panelMessages)
            {
                PanelResetPlan reset;
                bool resetting = _panelReset.TryGetValue(message.Id, out reset);

                if (!resetting && !_panelRunning) continue;

                long due;
                if (_panelNextDue.TryGetValue(message.Id, out due) && now < due) continue;

                SendPanelFrame(message, resetting ? reset : null);

                if (!resetting) continue;

                if (reset.HighRemain > 0) reset.HighRemain--;
                else if (reset.LowRemain > 0) reset.LowRemain--;

                if (reset.HighRemain <= 0 && reset.LowRemain <= 0) _panelReset.Remove(message.Id);
            }
        }

        /// <summary>开始 / 停止（同一个按钮切换）。</summary>
        private void BtnPanelPause_Click(object sender, RoutedEventArgs e)
        {
            if (_panelRunning) StopPanelSending(); else StartPanelSending();
        }

        /// <summary>开始：当前页所有报文从全 0 起算，按各自 cycle_ms 周期发送。</summary>
        private void StartPanelSending()
        {
            if (_panelConfig == null)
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

            _panelRunning = true;

            _panelHold.Clear();
            _panelToggle.Clear();
            _panelPulse.Clear();
            _panelReset.Clear();
            _panelNextDue.Clear();
            ClearPanelFrameDisplay();

            foreach (var message in _panelMessages)
            {
                var shadow = GetPanelShadow(message);
                Array.Clear(shadow, 0, shadow.Length);
                ShowPanelFrame(message, shadow); // 开始后立刻把当前页所有 ID 都列出来（全 0）
            }

            ApplyPanelVisuals();
            UpdatePanelPauseButton();

            Status("已开始：当前页 " + _panelMessages.Count + " 个报文按各自周期持续发送（全 0）");
        }

        /// <summary>停止：不再发送任何报文，长按 / 锁存 / 脉冲状态全部清回 0。</summary>
        private void StopPanelSending()
        {
            _panelRunning = false;

            _panelHold.Clear();
            _panelToggle.Clear();
            _panelPulse.Clear();
            _panelReset.Clear();
            _panelNextDue.Clear();

            ClearPanelFrameDisplay();
            ApplyPanelVisuals();
            UpdatePanelPauseButton();

            Status("已停止：当前页所有报文停止发送，按钮状态清回 0");
        }

        private void UpdatePanelPauseButton()
        {
            if (BtnPanelPause != null) BtnPanelPause.Content = _panelRunning ? "停止" : "开始";
        }

        // ---------------- 面板说明浮层（点“?”显示，鼠标离开 3 秒自动收起） ----------------

        private DispatcherTimer _panelHelpTimer;

        private void BtnPanelHelp_Click(object sender, RoutedEventArgs e)
        {
            PanelHelpPopup.IsOpen = !PanelHelpPopup.IsOpen;
        }

        private void PanelHelp_MouseEnter(object sender, MouseEventArgs e)
        {
            if (_panelHelpTimer != null) _panelHelpTimer.Stop();
        }

        private void PanelHelp_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_panelHelpTimer == null)
            {
                _panelHelpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                _panelHelpTimer.Tick += delegate
                {
                    _panelHelpTimer.Stop();
                    PanelHelpPopup.IsOpen = false;
                };
            }

            _panelHelpTimer.Stop();
            _panelHelpTimer.Start();
        }

        private void PanelHelpPopup_Closed(object sender, EventArgs e)
        {
            if (_panelHelpTimer != null) _panelHelpTimer.Stop();
        }

        /// <summary>全部复位：每个报文先发 5 帧全 1，再发 5 帧全 0；开始状态下之后继续按周期发 0。</summary>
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

            _panelHold.Clear();
            _panelToggle.Clear();
            _panelPulse.Clear();
            _panelNextDue.Clear();
            _panelReset.Clear();

            foreach (var message in _panelMessages)
            {
                _panelReset[message.Id] = new PanelResetPlan { HighRemain = 5, LowRemain = 5 };
                _panelNextDue[message.Id] = Environment.TickCount64;
            }

            ApplyPanelVisuals();

            Status("已开始复位：" + _panelMessages.Count + " 个报文各发 5 帧全 1、再 5 帧全 0"
                   + (_panelRunning ? "，之后继续按周期发送" : "，发完自动停住"));
        }

        /// <summary>保存“哪几个按钮在周期发送”这个组合到 panel_state.json。</summary>
        private void BtnPanelSaveState_Click(object sender, RoutedEventArgs e)
        {
            if (_panelConfig == null)
            {
                Status("还没有载入面板");
                return;
            }

            var state = new PanelStateFile();
            state.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            state.Panel = string.IsNullOrEmpty(_panelPath) ? string.Empty : Path.GetFileName(_panelPath);

            foreach (var item in CurrentPageItems())
            {
                if (item == null || item.TargetMessage == null || item.TargetSignal == null) continue;

                int remain;
                bool hold = _panelHold.TryGetValue(item, out remain);
                bool toggle = _panelToggle.Contains(item);
                if (!hold && !toggle) continue;

                state.Items.Add(new PanelStateItem
                {
                    Label = item.Label,
                    CanId = item.TargetMessage.IdText,
                    Signal = item.SignalName,
                    Mode = hold ? "hold" : "toggle",
                    Remain = hold ? remain : 0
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

            Status(state.Items.Count == 0
                ? "已保存面板状态：当前没有周期发送的按钮（存成空组合）"
                : "已保存面板状态：" + state.Items.Count + " 个周期发送按钮 → panel_state.json");
        }

        /// <summary>读取 panel_state.json，把里面记录的按钮恢复成周期发送。</summary>
        private void BtnPanelLoadState_Click(object sender, RoutedEventArgs e)
        {
            if (_panelConfig == null)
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

            if (state == null || state.Items == null)
            {
                Status("panel_state.json 格式不对（应该是 items 组合列表）");
                return;
            }

            _panelHold.Clear();
            _panelToggle.Clear();
            _panelPulse.Clear();
            _panelReset.Clear();
            _panelNextDue.Clear();
            ClearPanelFrameDisplay();

            int applied = 0;
            int missing = 0;

            foreach (var saved in state.Items)
            {
                var item = FindPanelItem(saved);
                if (item == null) { missing++; continue; }

                if (string.Equals(saved.Mode, "hold", StringComparison.OrdinalIgnoreCase))
                {
                    _panelHold[item] = saved.Remain > 0 ? saved.Remain : HoldFrames;
                }
                else
                {
                    _panelToggle.Add(item);
                }

                applied++;
            }

            ApplyPanelVisuals();

            Status("已载入面板状态：" + applied + " 个按钮"
                   + (missing > 0 ? "（" + missing + " 个在当前页找不到）" : string.Empty)
                   + (_panelRunning ? "，已按状态发送" : "，点“开始”后生效"));
        }

        /// <summary>按保存下来的 报文 ID + 信号名 找回面板按钮。</summary>
        private PanelItem FindPanelItem(PanelStateItem saved)
        {
            if (saved == null) return null;

            uint id;
            if (!TryParseHexUInt(saved.CanId, out id)) return null;

            foreach (var item in CurrentPageItems())
            {
                if (item == null || item.TargetMessage == null || item.TargetSignal == null) continue;
                if (item.TargetMessage.Id != id) continue;

                var name = string.IsNullOrEmpty(saved.Signal) ? item.SignalName : saved.Signal;
                if (string.Equals(item.SignalName, name, StringComparison.OrdinalIgnoreCase)) return item;
            }

            return null;
        }

        /// <summary>按影子数据和通道组一帧面板报文。</summary>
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

        /// <summary>取该报文的影子数据（全 0 起算，按钮只改自己那几位）。</summary>
        private byte[] GetPanelShadow(MessageDef message)
        {
            byte[] payload;
            if (_panelShadow.TryGetValue(message.Id, out payload) && payload != null && payload.Length == message.Dlc)
            {
                return payload;
            }

            payload = new byte[message.Dlc];
            _panelShadow[message.Id] = payload;
            return payload;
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
