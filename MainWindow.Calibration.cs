using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CanStudio.Can;
using Microsoft.Win32;

namespace CanStudio
{
    /// <summary>
    /// 「标定参数」页：UDS 0x22 / 0x2E 读写标定 DID。
    /// 流程按 D760 TVII 标定工具：10 03 进扩展会话 → 27 07/08（level 7，TEA）解锁 → 22/2E。
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<CalibrationParam> _calParams = new ObservableCollection<CalibrationParam>();
        private CancellationTokenSource _calCts;
        private bool _calUnlocked;
        private DateTime _calKeepAliveAt = DateTime.MinValue;

        private void InitCalibrationPage()
        {
            DgvCalParams.ItemsSource = _calParams;

            CmbCalKeySet.ItemsSource = new[] { "扩展（level 7）", "编程（level 5）" };
            CmbCalKeySet.SelectedIndex = 0;

            string table = Path.Combine(AppContext.BaseDirectory, "calibration.xml");
            if (File.Exists(table)) LoadCalibrationTable(table);
        }

        // ---------------- 标定表 ----------------

        private void LoadCalibrationTable(string path)
        {
            List<CalibrationParam> list;
            string error;

            if (!CalibrationValue.TryLoadTable(path, out list, out error))
            {
                SetCalStatus("! " + error);
                AppendCal("! " + error);
                return;
            }

            _calParams.Clear();
            foreach (var item in list) _calParams.Add(item);

            int groups = list.Select(p => p.Group).Distinct().Count();
            SetCalStatus("已载入 " + Path.GetFileName(path) + "：" + list.Count + " 个参数 / " + groups + " 组");
            AppendCal("· 标定表：" + path + "（" + list.Count + " 个参数）");
        }

        private void BtnCalImport_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择标定表 XML",
                Filter = "标定表 XML|*.xml|所有文件|*.*"
            };

            if (dialog.ShowDialog(this) != true) return;
            LoadCalibrationTable(dialog.FileName);
        }

        // ---------------- 解锁（10 03 + 27） ----------------

        private void BtnCalUnlock_Click(object sender, RoutedEventArgs e)
        {
            _ = RunCalUnlockAsync();
        }

        private async Task RunCalUnlockAsync()
        {
            UdsClient uds;
            string error;
            if (!EnsureCalUds(out uds, out error))
            {
                SetCalStatus("! " + error);
                return;
            }

            _calCts = new CancellationTokenSource();
            SetCalBusy(true);
            try
            {
                bool ok = await UnlockAsync(uds, _calCts.Token);
                SetCalStatus(ok ? "已解锁（level 7），可以读取/写入标定 DID" : "解锁失败，请查看下方记录");
            }
            catch (OperationCanceledException)
            {
                SetCalStatus("! 已停止");
            }
            catch (Exception ex)
            {
                SetCalStatus("! " + ex.Message);
                AppendCal("! " + ex.Message);
            }
            finally
            {
                SetCalBusy(false);
                _calCts = null;
            }
        }

        /// <summary>进扩展会话 + 27 07/08 解锁；失败时把 NRC 写进记录。</summary>
        private async Task<bool> UnlockAsync(UdsClient uds, CancellationToken token)
        {
            int timeout = CalTimeoutMs();

            var session = await uds.RequestAsync(new byte[] { 0x10, 0x03 }, timeout, token);
            if (!IsPositive(session, 0x50))
            {
                AppendCal("> 10 03    < " + Hex(session) + "   " + DescribeResponse(session));
                _calUnlocked = false;
                return false;
            }
            AppendCal("> 10 03    < " + Hex(session) + "   已进入扩展会话");

            _calUnlocked = false;

            var seedResp = await uds.RequestAsync(new byte[] { 0x27, 0x07 }, timeout, token);
            if (seedResp.Length < 6 || seedResp[0] != 0x67 || seedResp[1] != 0x07)
            {
                AppendCal("> 27 07    < " + Hex(seedResp) + "   " + DescribeResponse(seedResp));
                return false;
            }

            var seed = new byte[4];
            Array.Copy(seedResp, 2, seed, 0, 4);
            AppendCal("> 27 07    < " + Hex(seedResp) + "   种子 " + Hex(seed));

            ushort toolId;
            if (!TryParseHexNumber(TxtCalToolId.Text, out toolId) || toolId > 0xFFFF)
            {
                AppendCal("! 工具 ID 无效，已按 0x00F1 处理");
                toolId = 0x00F1;
            }

            var table = CmbCalKeySet.SelectedIndex == 1 ? UdsSecurityAccess.ProgramKeys : UdsSecurityAccess.ExtendedKeys;
            var key = UdsSecurityAccess.ComputeKey(seed, table, toolId);

            var request = new byte[18];
            request[0] = 0x27;
            request[1] = 0x08;
            Array.Copy(key, 0, request, 2, 16);

            var keyResp = await uds.RequestAsync(request, timeout, token);
            if (keyResp.Length >= 2 && keyResp[0] == 0x67 && keyResp[1] == 0x08)
            {
                _calUnlocked = true;
                _calKeepAliveAt = DateTime.UtcNow;
                AppendCal("> 27 08    < " + Hex(keyResp) + "   密钥 " + Hex(key) + "   解锁成功");
                return true;
            }

            AppendCal("> 27 08    < " + Hex(keyResp) + "   " + DescribeResponse(keyResp) + "（密钥 " + Hex(key) + "）");
            return false;
        }

        // ---------------- 读取 ----------------

        private void BtnCalReadAll_Click(object sender, RoutedEventArgs e)
        {
            _ = RunCalReadAsync(null);
        }

        private void BtnCalReadSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = DgvCalParams.SelectedItems.OfType<CalibrationParam>().ToList();
            if (selected.Count == 0)
            {
                SetCalStatus("! 请先在表格里选中要读取的行");
                return;
            }
            _ = RunCalReadAsync(selected);
        }

        private async Task RunCalReadAsync(List<CalibrationParam> only)
        {
            UdsClient uds;
            string error;
            if (!EnsureCalUds(out uds, out error))
            {
                SetCalStatus("! " + error);
                return;
            }

            var targets = only ?? _calParams.ToList();
            if (targets.Count == 0)
            {
                SetCalStatus("! 还没有标定表，请先点“导入标定表…”");
                return;
            }

            _calCts = new CancellationTokenSource();
            SetCalBusy(true);

            int ok = 0;
            int fail = 0;
            int total = targets.Count;

            try
            {
                if (!_calUnlocked)
                {
                    SetCalStatus("正在解锁…");
                    if (!await UnlockAsync(uds, _calCts.Token))
                    {
                        SetCalStatus("! 解锁失败，未开始读取");
                        return;
                    }
                }

                for (int i = 0; i < targets.Count; i++)
                {
                    _calCts.Token.ThrowIfCancellationRequested();
                    await KeepAliveAsync(uds, _calCts.Token);

                    var item = targets[i];
                    string status = await ReadParamAsync(uds, item, _calCts.Token);
                    if (status == "OK") ok++; else fail++;

                    SetCalStatus("读取中 " + (i + 1) + "/" + total + "  DID " + item.DidText + "   成功 " + ok + "  失败 " + fail);

                    if (_calCts.Token.IsCancellationRequested) break;
                    await Task.Delay(30, _calCts.Token);
                }

                SetCalStatus("读取完成：成功 " + ok + " / 失败 " + fail + " / 共 " + total);
                AppendCal("· 读取完成：成功 " + ok + "，失败 " + fail);
            }
            catch (OperationCanceledException)
            {
                SetCalStatus("! 已停止（成功 " + ok + " / 失败 " + fail + "）");
            }
            catch (Exception ex)
            {
                SetCalStatus("! " + ex.Message);
                AppendCal("! " + ex.Message);
            }
            finally
            {
                SetCalBusy(false);
                _calCts = null;
            }
        }

        /// <summary>读一个 DID（0x22），返回状态文本。</summary>
        private async Task<string> ReadParamAsync(UdsClient uds, CalibrationParam item, CancellationToken token)
        {
            var request = new byte[] { 0x22, (byte)(item.Did >> 8), (byte)(item.Did & 0xFF) };

            try
            {
                var response = await uds.RequestAsync(request, CalTimeoutMs(), token);

                if (response.Length >= 3 && response[0] == 0x62 &&
                    response[1] == (byte)(item.Did >> 8) && response[2] == (byte)(item.Did & 0xFF))
                {
                    var data = new byte[response.Length - 3];
                    Array.Copy(response, 3, data, 0, data.Length);
                    item.SetCurrent(data);
                    item.Status = "OK";
                    return "OK";
                }

                item.Status = DescribeShort(response);
                return item.Status;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                item.Status = ex is TimeoutException ? "超时" : "错误";
                return item.Status;
            }
        }

        // ---------------- 写入 ----------------

        private void BtnCalWrite_Click(object sender, RoutedEventArgs e)
        {
            _ = RunCalWriteAsync();
        }

        private async Task RunCalWriteAsync()
        {
            var selected = DgvCalParams.SelectedItems.OfType<CalibrationParam>().ToList();
            if (selected.Count == 0)
            {
                SetCalStatus("! 请先在表格里选中要写入的行");
                return;
            }

            // 先确认每一行的写入值能解析，避免写一半才发现格式错
            var plan = new List<Tuple<CalibrationParam, byte[]>>();
            foreach (var item in selected)
            {
                string text = string.IsNullOrWhiteSpace(item.WritableValue) ? item.CurrentText : item.WritableValue;
                if (string.Equals(text, "—", StringComparison.Ordinal))
                {
                    SetCalStatus("! DID " + item.DidText + " 还没有值：先读取，或直接填“写入值”");
                    return;
                }

                byte[] data;
                string error;
                if (!CalibrationValue.TryParseValue(text, item.DataType, out data, out error))
                {
                    SetCalStatus("! DID " + item.DidText + "：" + error);
                    return;
                }

                plan.Add(Tuple.Create(item, data));
            }

            UdsClient uds;
            string error2;
            if (!EnsureCalUds(out uds, out error2))
            {
                SetCalStatus("! " + error2);
                return;
            }

            _calCts = new CancellationTokenSource();
            SetCalBusy(true);

            int ok = 0;
            int fail = 0;

            try
            {
                if (!_calUnlocked && !await UnlockAsync(uds, _calCts.Token))
                {
                    SetCalStatus("! 解锁失败，未执行写入");
                    return;
                }

                foreach (var step in plan)
                {
                    _calCts.Token.ThrowIfCancellationRequested();
                    await KeepAliveAsync(uds, _calCts.Token);

                    var item = step.Item1;
                    var data = step.Item2;

                    var request = new byte[3 + data.Length];
                    request[0] = 0x2E;
                    request[1] = (byte)(item.Did >> 8);
                    request[2] = (byte)(item.Did & 0xFF);
                    Array.Copy(data, 0, request, 3, data.Length);

                    try
                    {
                        var response = await uds.RequestAsync(request, CalTimeoutMs(), _calCts.Token);
                        if (response.Length >= 3 && response[0] == 0x6E &&
                            response[1] == (byte)(item.Did >> 8) && response[2] == (byte)(item.Did & 0xFF))
                        {
                            string readBack = await ReadParamAsync(uds, item, _calCts.Token);
                            bool same = string.Equals(item.CurrentText, CalibrationValue.Hex(data), StringComparison.OrdinalIgnoreCase);

                            if (readBack == "OK" && same)
                            {
                                item.Status = "写入OK";
                                ok++;
                                AppendCal("· 写 " + item.DidText + " = " + CalibrationValue.Hex(data) + "  回读一致");
                            }
                            else
                            {
                                item.Status = readBack == "OK" ? "回读不一致" : readBack;
                                fail++;
                                AppendCal("· 写 " + item.DidText + " = " + CalibrationValue.Hex(data) + "  回读 " + item.CurrentText);
                            }
                        }
                        else
                        {
                            item.Status = DescribeShort(response);
                            fail++;
                            AppendCal("· 写 " + item.DidText + " 失败：" + DescribeShort(response));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Status = ex is TimeoutException ? "超时" : "错误";
                        fail++;
                    }

                    await Task.Delay(30, _calCts.Token);
                }

                SetCalStatus("写入完成：成功 " + ok + " / 失败 " + fail + " / 共 " + plan.Count);
            }
            catch (OperationCanceledException)
            {
                SetCalStatus("! 已停止（成功 " + ok + " / 失败 " + fail + "）");
            }
            catch (Exception ex)
            {
                SetCalStatus("! " + ex.Message);
                AppendCal("! " + ex.Message);
            }
            finally
            {
                SetCalBusy(false);
                _calCts = null;
            }
        }

        // ---------------- 公共辅助 ----------------

        private void BtnCalStop_Click(object sender, RoutedEventArgs e)
        {
            var cts = _calCts;
            if (cts != null) cts.Cancel();
        }

        /// <summary>取（或创建）UDS 客户端，并按本页设置配置物理请求/响应 ID。</summary>
        private bool EnsureCalUds(out UdsClient uds, out string error)
        {
            uds = null;
            error = null;

            var device = _device;
            if (device == null || !device.IsOpen)
            {
                error = "请先在上方设备栏点击 Attach 连接设备";
                return false;
            }

            uint txId;
            uint rxId;
            if (!TryParseId(TxtCalTxId.Text, out txId, out error)) return false;
            if (!TryParseId(TxtCalRxId.Text, out rxId, out error)) return false;

            var client = _uds;
            if (client == null)
            {
                client = new UdsClient();
                client.Transmit = TxUdsFrame;
                _uds = client;
            }

            client.TxId = txId;
            client.RxId = rxId;
            client.ExtendedId = ChkCalExt.IsChecked == true;
            client.Channel = SelectedChannelIndex(CmbCalChannel);

            uds = client;
            return true;
        }

        /// <summary>读数期间每 2 秒发一次 3E 80，避免 S3（5s）超时退回默认会话、把安全等级清掉。</summary>
        private async Task KeepAliveAsync(UdsClient uds, CancellationToken token)
        {
            if ((DateTime.UtcNow - _calKeepAliveAt).TotalMilliseconds < 2000) return;

            try
            {
                await uds.RequestAsync(new byte[] { 0x3E, 0x80 }, 200, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 保持会话是尽力而为：失败了继续读，后面自然会报 NRC
            }

            _calKeepAliveAt = DateTime.UtcNow;
        }

        private int CalTimeoutMs()
        {
            int timeout;
            if (!int.TryParse((TxtCalTimeout.Text ?? "300").Trim(), out timeout) || timeout < 50) timeout = 300;
            return timeout;
        }

        private static bool IsPositive(byte[] response, byte expected)
        {
            return response != null && response.Length > 0 && response[0] == expected;
        }

        private static bool TryParseHexNumber(string text, out ushort value)
        {
            string token = (text ?? string.Empty).Trim();
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) token = token.Substring(2);
            return ushort.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static string DescribeShort(byte[] response)
        {
            if (response == null || response.Length == 0) return "空响应";
            if (response[0] == 0x7F && response.Length >= 3) return "NRC " + response[2].ToString("X2");
            return "异常 " + Hex(response);
        }

        private void SetCalBusy(bool busy)
        {
            BtnCalUnlock.IsEnabled = !busy;
            BtnCalImport.IsEnabled = !busy;
            BtnCalReadAll.IsEnabled = !busy;
            BtnCalReadSel.IsEnabled = !busy;
            BtnCalWrite.IsEnabled = !busy;
            BtnCalStop.IsEnabled = busy;
        }

        private void SetCalStatus(string text)
        {
            if (TxtCalStatus != null) TxtCalStatus.Text = text;
        }

        private void AppendCal(string line)
        {
            if (TxtCalLog == null) return;
            TxtCalLog.AppendText(line + Environment.NewLine);
            TxtCalLog.ScrollToEnd();
        }
    }
}
