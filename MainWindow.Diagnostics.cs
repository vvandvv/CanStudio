using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CanStudio.Can;
using CanStudio.Devices;
using CanStudio.Interop;

namespace CanStudio
{
    /// <summary>分析仪诊断页：板卡信息、控制器状态、单通道环回、波特率侦测。</summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<BaudProbe> _diagProbes = new ObservableCollection<BaudProbe>();
        private DispatcherTimer _diagStatusTimer;
        private CancellationTokenSource _diagCts;
        private bool _diagBusy;

        private void InitDiagnostics()
        {
            DgDiagBaud.ItemsSource = _diagProbes;

            CmbDiagLoopBaud.ItemsSource = CanCatalog.BaudRates;
            CmbDiagLoopBaud.SelectedIndex = 2; // 500 kbps，与设备默认配置一致

            RefreshDiagChannels();

            _diagStatusTimer = new DispatcherTimer();
            _diagStatusTimer.Interval = TimeSpan.FromSeconds(1);
            _diagStatusTimer.Tick += (s, e) => RefreshDiagStatus();

            Closed += (s, e) =>
            {
                if (_diagStatusTimer != null) _diagStatusTimer.Stop();
                if (_diagCts != null) _diagCts.Cancel();
            };
        }

        /// <summary>按当前设备配置刷新诊断页的通道下拉（状态、环回、侦测各一个，各自保留原选择）。</summary>
        private void RefreshDiagChannels()
        {
            var options = new List<ChannelOption>();

            if (_attached)
            {
                foreach (var index in _activeChannels) options.Add(new ChannelOption("CH" + (index + 1), index));
            }
            else if (_profile != null)
            {
                foreach (var channel in _profile.Channels)
                {
                    if (channel.Enabled) options.Add(new ChannelOption("CH" + channel.Index, (uint)(channel.Index - 1)));
                }
            }

            FillChannelBox(CmbDiagChannel, options);
            FillChannelBox(CmbDiagLoopChannel, options);
            FillChannelBox(CmbDiagDetectChannel, options);
        }

        /// <summary>重建下拉项并尽量保持原来的通道选择。</summary>
        private static void FillChannelBox(ComboBox box, List<ChannelOption> options)
        {
            if (box == null) return;

            uint current = 0;
            var selected = box.SelectedItem as ChannelOption;
            if (selected != null) current = selected.Index;

            box.ItemsSource = options;
            if (options.Count == 0) return;

            int pick = 0;
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i].Index == current) { pick = i; break; }
            }
            box.SelectedIndex = pick;
        }

        /// <summary>
        /// 取一个可用于诊断的设备句柄：已 Attach 时复用（owned=false），否则按当前选中项临时打开（owned=true，用完必须 Dispose）。
        /// 同一块硬件不能被两个句柄同时打开，所以绝不能在已 Attach 时再 Open 一次。
        /// </summary>
        private CanDevice AcquireDiagnosticDevice(out bool owned)
        {
            owned = false;

            if (_device != null && _device.IsOpen) return _device;

            var item = CmbDevice.SelectedItem as DiscoveredDevice;
            if (item == null)
            {
                Status("诊断：请先在上方设备栏选择一个设备");
                return null;
            }

            var device = new CanDevice(item.Type, item.Index);
            bool opened;
            try
            {
                opened = device.Open();
            }
            catch (Exception ex)
            {
                Status("诊断：打开设备失败 — " + ex.Message);
                return null;
            }

            if (!opened)
            {
                device.Dispose();
                Status("诊断：VCI_OpenDevice 失败，" + item.Name + " 可能被其它程序占用");
                return null;
            }

            owned = true;
            return device;
        }

        /// <summary>
        /// 诊断把通道重配之后恢复通道：先按 devices 配置重新初始化，失败则整机重开再恢复全部通道。
        /// 驱动在通道被反复 Reset/Init 后偶尔会拒绝 VCI_InitCAN（返回 0），必须兜底，否则通道就废了。
        /// </summary>
        private void RestoreChannel(uint index)
        {
            if (!_attached || _device == null) return;
            if (!_activeChannels.Contains(index)) return;
            if (_profile == null) return;

            if (TryInitChannel(index))
            {
                var profile = _profile.Channels.FirstOrDefault(c => c.Index == (int)index + 1);
                var baud = profile == null ? null : CanCatalog.FindBaudRate(profile.Bitrate);
                Status("诊断完成，CH" + (index + 1) + " 已按 " + (baud == null ? "原配置" : baud.Name) + " 恢复接收");
                return;
            }

            // 兜底：等价于手动 Detach + Attach，把整块设备重开一遍
            if (ReopenDevice())
            {
                bool allOk = true;
                foreach (var active in _activeChannels.ToList())
                {
                    if (!TryInitChannel(active)) allOk = false;
                }

                Status(allOk
                    ? "驱动拒绝了通道重配，已自动重开设备并恢复全部通道"
                    : "设备已重开，但仍有通道初始化失败，请 Detach 后重新 Attach");
                return;
            }

            Status("诊断：CH" + (index + 1) + " 恢复失败，请 Detach 后重新 Attach");
        }

        /// <summary>按 devices 配置重新初始化并启动一个通道，失败时重试几次。</summary>
        private bool TryInitChannel(uint index)
        {
            if (_device == null || !_device.IsOpen || _profile == null) return false;

            var profile = _profile.Channels.FirstOrDefault(c => c.Index == (int)index + 1);
            if (profile == null) return false;

            var baud = CanCatalog.FindBaudRate(profile.Bitrate) ?? CanCatalog.BaudRates[2];

            byte filter = 0;
            uint accCode = 0;
            uint accMask = 0xFFFFFFFF;
            if (profile.FilterEnabled)
            {
                TryParseHexUInt(profile.AccCode, out accCode);
                TryParseHexUInt(profile.AccMask, out accMask);
                filter = 1;
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                // 通道可能还在错误被动/总线关闭状态，先复位让控制器回到可配置状态
                ControlCanNative.VCI_ResetCAN(_device.DevType, _device.DevIndex, index);
                Thread.Sleep(80);

                var channel = _device.InitChannel(index, baud.Timing0, baud.Timing1,
                    filter, accCode, accMask, (byte)(profile.IsListenOnly ? 1 : 0));
                if (channel != null && _device.StartChannel(index))
                {
                    ControlCanNative.VCI_ClearBuffer(_device.DevType, _device.DevIndex, index);
                    channel.Received += OnFrameReceived;
                    channel.Start();
                    return true;
                }

                Thread.Sleep(120);
            }

            return false;
        }

        /// <summary>关闭并重新打开设备（不停用 self 的 Attach 状态），成功后 _device 指向新句柄。</summary>
        private bool ReopenDevice()
        {
            var old = _device;
            if (old == null) return false;

            uint type = old.DevType;
            uint devIndex = old.DevIndex;

            foreach (var active in _activeChannels.ToList()) old.StopReceiveLoop(active);
            Thread.Sleep(150);
            old.Dispose();

            var fresh = new CanDevice(type, devIndex);
            bool opened;
            try
            {
                opened = fresh.Open();
            }
            catch
            {
                opened = false;
            }

            if (!opened)
            {
                fresh.Dispose();
                Detach();
                Status("设备重新打开失败，已断开，请检查 USB 连接后重新 Attach");
                return false;
            }

            _device = fresh;
            return true;
        }

        /// <summary>切到诊断页时刷新通道列表，避免每次自动刷新都重建下拉。</summary>
        private void MainTab_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            // ComboBox 的 SelectionChanged 也会冒泡上来，只处理 TabControl 自己的切换
            if (!ReferenceEquals(e.Source, sender)) return;

            var tab = sender as System.Windows.Controls.TabControl;
            if (tab == null) return;

            var item = tab.SelectedItem as System.Windows.Controls.TabItem;
            if (item == null) return;

            if (string.Equals(item.Header as string, "分析仪诊断", StringComparison.Ordinal))
            {
                RefreshDiagChannels();
                RefreshDiagStatus();
            }
        }

        // ---------------- 板卡信息 ----------------

        private void BtnDiagBoard_Click(object sender, RoutedEventArgs e)
        {
            bool owned;
            var device = AcquireDiagnosticDevice(out owned);
            if (device == null) return;

            try
            {
                var info = CanDiagnostics.ReadBoardInfo(device);
                if (!info.HasValue)
                {
                    TxtDiagBoard.Text = "VCI_ReadBoardInfo 返回失败（设备可能已拔出）";
                    TxtDiagBoardHint.Text = string.Empty;
                    return;
                }

                var b = info.Value;
                var text = new StringBuilder();
                text.AppendLine("硬件版本   " + VersionText(b.HwVersion) + "   (" + Hex16(b.HwVersion) + ")");
                text.AppendLine("固件版本   " + VersionText(b.FwVersion) + "   (" + Hex16(b.FwVersion) + ")");
                text.AppendLine("驱动版本   " + VersionText(b.DrVersion) + "   (" + Hex16(b.DrVersion) + ")");
                text.AppendLine("接口库版本 " + VersionText(b.InVersion) + "   (" + Hex16(b.InVersion) + ")");
                text.AppendLine("中断号     " + b.IrqNum);
                text.AppendLine("通道数     " + b.CanNum);
                text.AppendLine("序列号     " + Safe(b.SerialNumber));
                text.AppendLine("硬件型号   " + Safe(b.HwType));
                TxtDiagBoard.Text = text.ToString().TrimEnd();
                TxtDiagBoardHint.Text = owned ? "临时句柄读取" : "当前已连接设备";
            }
            finally
            {
                if (owned) device.Dispose();
            }
        }

        // ---------------- 控制器状态 ----------------

        private void BtnDiagStatus_Click(object sender, RoutedEventArgs e)
        {
            RefreshDiagChannels();
            RefreshDiagStatus();
        }

        private void ChkDiagAuto_Changed(object sender, RoutedEventArgs e)
        {
            if (_diagStatusTimer == null) return;

            if (ChkDiagAuto.IsChecked == true)
            {
                _diagStatusTimer.Start();
                RefreshDiagStatus();
            }
            else
            {
                _diagStatusTimer.Stop();
            }
        }

        private void RefreshDiagStatus()
        {
            if (_diagBusy) return;

            if (_device == null || !_device.IsOpen)
            {
                TxtDiagStatus.Text = "未 Attach 设备：请先在上方设备栏点 Attach，自动刷新才有意义。";
                return;
            }

            if (CmbDiagChannel.SelectedItem == null)
            {
                TxtDiagStatus.Text = "设备配置里没有启用的通道。";
                return;
            }

            uint channel = SelectedChannelIndex(CmbDiagChannel);
            var status = CanDiagnostics.ReadCanStatus(_device, channel);
            if (!status.HasValue)
            {
                TxtDiagStatus.Text = "VCI_ReadCANStatus 返回失败（通道未初始化或设备已拔出）";
                return;
            }

            var s = status.Value;
            var text = new StringBuilder();
            text.AppendLine("CH" + (channel + 1) + "  " + DateTime.Now.ToString("HH:mm:ss"));
            text.AppendLine("ErrInterrupt " + Hex8(s.ErrInterrupt) + "   Mode " + Hex8(s.RegMode) + "   Status " + Hex8(s.RegStatus));
            text.AppendLine("ECCapture " + Hex8(s.RegECCapture) + "   ALCapture " + Hex8(s.RegALCapture) + "   EWLimit " + Hex8(s.RegEWLimit));
            text.AppendLine("REC " + s.RegRECounter + "   TEC " + s.RegTECounter);
            text.Append(StateText(s));
            TxtDiagStatus.Text = text.ToString();
        }

        private void BtnDiagErr_Click(object sender, RoutedEventArgs e)
        {
            RefreshDiagChannels();

            if (_device == null || !_device.IsOpen)
            {
                Status("诊断：请先 Attach 设备");
                return;
            }
            if (CmbDiagChannel.SelectedItem == null) return;

            uint channel = SelectedChannelIndex(CmbDiagChannel);
            var info = CanDiagnostics.ReadErrInfo(_device, channel);
            if (!info.HasValue)
            {
                TxtDiagStatus.Text = "VCI_ReadErrInfo 返回失败（通道未初始化或设备已拔出）";
                return;
            }

            var err = info.Value;
            var text = new StringBuilder();
            text.AppendLine("CH" + (channel + 1) + "  " + DateTime.Now.ToString("HH:mm:ss"));
            text.AppendLine("错误码   0x" + err.ErrCode.ToString("X8") + "  " + ErrorCodeText(err.ErrCode));

            var passive = err.PassiveErrData;
            text.Append("错误数据 ");
            if (passive == null || passive.Length == 0) text.Append("无");
            else text.Append(string.Join(" ", passive.Select(b => b.ToString("X2")).ToArray()));
            text.AppendLine();
            text.Append("仲裁丢失位 " + Hex8(err.ArLostErrData));
            TxtDiagStatus.Text = text.ToString();
        }

        private static string StateText(VciCanStatus s)
        {
            var list = new List<string>();
            if (s.RegTECounter >= 255) list.Add("总线关闭");
            else if (s.RegTECounter >= 128) list.Add("错误被动");
            else if (s.RegTECounter >= 96) list.Add("错误警告");
            else list.Add("错误主动");

            if ((s.RegStatus & 0x01) != 0) list.Add("接收缓冲满");
            if ((s.RegStatus & 0x02) != 0) list.Add("数据溢出");
            if ((s.RegStatus & 0x04) != 0) list.Add("发送缓冲释放");
            if ((s.RegStatus & 0x08) != 0) list.Add("发送完成");
            if ((s.RegStatus & 0x10) != 0) list.Add("接收中");
            if ((s.RegStatus & 0x20) != 0) list.Add("发送中");
            if ((s.RegMode & 0x01) != 0) list.Add("复位模式");

            return "判定 " + string.Join("，", list.ToArray());
        }

        private static string ErrorCodeText(uint code)
        {
            switch (code)
            {
                case 0: return "无错误";
                case 1: return "USB 接收溢出";
                case 2: return "USB 发送溢出";
                case 3: return "CAN 控制器错误报警";
                case 4: return "CAN 控制器错误被动";
                case 5: return "CAN 控制器总线关闭";
                default: return "未知错误码";
            }
        }

        // ---------------- 单通道环回 ----------------

        private async void BtnDiagLoop_Click(object sender, RoutedEventArgs e)
        {
            await RunLoopbackTest(CmbDiagLoopMode.SelectedIndex != 1);
        }

        /// <summary>
        /// 单通道环回。internalLoop=true 走控制器内部环回（Mode=2，不接线也会通过，只验证控制器与 USB 通路）；
        /// false 走外部环回（正常模式发送并监听回显，未接线或总线上无节点时会失败）。
        /// </summary>
        private async Task RunLoopbackTest(bool internalLoop)
        {
            if (_diagBusy) return;
            RefreshDiagChannels();

            if (CmbDiagLoopChannel.SelectedItem == null)
            {
                Status("诊断：没有可用的通道");
                return;
            }

            var baud = CmbDiagLoopBaud.SelectedItem as BaudRateItem ?? CanCatalog.BaudRates[2];
            uint channel = SelectedChannelIndex(CmbDiagLoopChannel);

            bool owned;
            var device = AcquireDiagnosticDevice(out owned);
            if (device == null) return;

            // 已 Attach 且该通道在跑接收循环时，必须先停掉托管接收，测完再按配置恢复
            bool restore = !owned && _attached && _activeChannels.Contains(channel);

            _diagBusy = true;
            BtnDiagLoop.IsEnabled = false;
            BtnDiagDetect.IsEnabled = false;

            TxtDiagLoop.Text = (internalLoop ? "内部环回" : "外部环回")
                + "：正在以 " + baud.Name + " 测试 CH" + (channel + 1) + " …";

            try
            {
                if (restore)
                {
                    _device.StopReceiveLoop(channel);
                    await Task.Delay(150); // 让后台接收线程退出 VCI_Receive
                }

                var result = internalLoop
                    ? await Task.Run(() => CanDiagnostics.LoopbackSelfTest(device, channel, baud, 5, 1500))
                    : await Task.Run(() => CanDiagnostics.ExternalLoopbackTest(device, channel, baud, 5, 200));

                var text = string.Format("CH{0} @ {1}\r\n{2}\r\n发送 {3} 帧，收回 {4} 帧，内容匹配 {5} 帧，用时 {6} ms",
                    channel + 1, baud.Name, result.Message, result.Sent, result.Received, result.Matched, result.ElapsedMs);

                if (!internalLoop)
                {
                    text += string.Format("\r\nTEC {0} → {1}   ECC 0x{2}", result.TecBefore, result.TecAfter, result.EccAfter.ToString("X2"));

                    if (result.Matched == 0)
                    {
                        text += result.TecAfter > result.TecBefore
                            ? "\r\n判定：没有收到回显且 TEC 增长，说明总线上没有节点应答 —— 多半是没接线、接反（CAN_H/CAN_L）或对端不在线。"
                            : "\r\n判定：没有收到回显，但 TEC 未增长，说明帧发出去了却没有节点把它送回来（外部环回需要总线上有回显/镜像节点，或用 CH1-CH2 对接线）。";
                    }
                }

                TxtDiagLoop.Text = (internalLoop ? "内部环回：" : "外部环回：") + text;
                Status("诊断：" + result.Message);
            }
            catch (Exception ex)
            {
                TxtDiagLoop.Text = (internalLoop ? "内部环回异常：" : "外部环回异常：") + ex.Message;
            }
            finally
            {
                if (restore) RestoreChannel(channel);
                if (owned) device.Dispose();

                _diagBusy = false;
                BtnDiagLoop.IsEnabled = true;
                BtnDiagDetect.IsEnabled = true;
            }
        }

        // ---------------- 波特率侦测 ----------------

        private async void BtnDiagDetect_Click(object sender, RoutedEventArgs e)
        {
            if (_diagBusy) return;
            RefreshDiagChannels();

            if (CmbDiagDetectChannel.SelectedItem == null)
            {
                Status("诊断：没有可用的通道");
                return;
            }

            int listenMs;
            if (!int.TryParse((TxtDiagListen.Text ?? string.Empty).Trim(), out listenMs)) listenMs = 300;
            if (listenMs < 50) listenMs = 50;
            if (listenMs > 3000) listenMs = 3000;
            TxtDiagListen.Text = listenMs.ToString();

            uint channel = SelectedChannelIndex(CmbDiagDetectChannel);

            bool owned;
            var device = AcquireDiagnosticDevice(out owned);
            if (device == null) return;

            bool restore = !owned && _attached && _activeChannels.Contains(channel);

            _diagBusy = true;
            _diagProbes.Clear();
            _diagCts = new CancellationTokenSource();
            var token = _diagCts.Token;

            BtnDiagDetect.IsEnabled = false;
            BtnDiagLoop.IsEnabled = false;
            BtnDiagStop.IsEnabled = true;
            TxtDiagDetect.Text = "正在逐档侦测 CH" + (channel + 1) + "，每档 " + listenMs + " ms…";

            try
            {
                if (restore)
                {
                    _device.StopReceiveLoop(channel);
                    await Task.Delay(150);
                }

                var candidates = CanCatalog.BaudRates.ToList();
                var results = await Task.Run(() => CanDiagnostics.DetectBaud(device, channel, candidates, listenMs,
                    probe => Dispatcher.BeginInvoke(new Action(() => _diagProbes.Add(probe))), token), token);

                var best = results.Where(p => p.Candidate).OrderByDescending(p => p.Frames).FirstOrDefault();
                if (best != null)
                {
                    TxtDiagDetect.Text = string.Format("推荐：{0}（{1} 帧，REC {2}，TEC {3}）。这只是旁听判定，建议把该通道波特率改成这个值后重新 Attach 验证。",
                        best.Baud.Name, best.Frames, best.RecText, best.TecText);
                }
                else if (results.Any(p => p.Frames > 0))
                {
                    TxtDiagDetect.Text = "所有档位都只收到零星帧或伴随错误计数，无法判定。请确认对端波特率在支持的 9 档之内，且总线有持续发帧。";
                }
                else
                {
                    TxtDiagDetect.Text = "没有任何档位收到帧：总线可能没有节点发帧、没有接 CAN_H/CAN_L，或缺少 120Ω 终端电阻。";
                }

                Status("诊断：波特率侦测完成");
            }
            catch (OperationCanceledException)
            {
                TxtDiagDetect.Text = "已停止侦测。";
            }
            catch (Exception ex)
            {
                TxtDiagDetect.Text = "侦测失败：" + ex.Message;
            }
            finally
            {
                if (restore) RestoreChannel(channel);
                if (owned) device.Dispose();

                if (_diagCts != null)
                {
                    _diagCts.Dispose();
                    _diagCts = null;
                }

                _diagBusy = false;
                BtnDiagDetect.IsEnabled = true;
                BtnDiagLoop.IsEnabled = true;
                BtnDiagStop.IsEnabled = false;
            }
        }

        private void BtnDiagStop_Click(object sender, RoutedEventArgs e)
        {
            var cts = _diagCts;
            if (cts != null) cts.Cancel();
        }

        // ---------------- 格式化小工具 ----------------

        private static string Safe(string text)
        {
            return string.IsNullOrWhiteSpace(text) ? "（空）" : text.Trim();
        }

        private static string Hex8(byte value)
        {
            return "0x" + value.ToString("X2");
        }

        private static string Hex16(ushort value)
        {
            return "0x" + value.ToString("X4");
        }

        private static string VersionText(ushort version)
        {
            return string.Format("V{0}.{1}", version >> 8, version & 0xFF);
        }
    }
}
