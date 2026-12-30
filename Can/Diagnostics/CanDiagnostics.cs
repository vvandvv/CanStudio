using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using CanStudio.Interop;

namespace CanStudio.Can
{
    /// <summary>单通道环回自测结果。</summary>
    public sealed class LoopbackResult
    {
        public bool Ok;
        public int Sent;
        public int Received;
        public int Matched;
        public long ElapsedMs;
        public string Message;

        /// <summary>外部环回用：发送前后的发送错误计数，用来区分「没接线」和「收到回显」。</summary>
        public int TecBefore;
        public int TecAfter;

        /// <summary>外部环回用：结束时的错误代码捕获寄存器。</summary>
        public byte EccAfter;

        public static LoopbackResult Fail(string message)
        {
            return new LoopbackResult { Ok = false, Message = message };
        }
    }

    /// <summary>波特率扫描中单个候选档位的探测数据。</summary>
    public sealed class BaudProbe
    {
        public BaudRateItem Baud { get; set; }
        public int Frames { get; set; }
        public byte? Rec { get; set; }
        public byte? Tec { get; set; }
        public byte? ErrCapture { get; set; }
        public byte? ErrInterrupt { get; set; }
        public bool Candidate { get; set; }

        public string BaudName
        {
            get { return Baud == null ? string.Empty : Baud.Name; }
        }

        public string FramesText
        {
            get { return Frames < 0 ? "初始化失败" : Frames.ToString(); }
        }

        public string RecText
        {
            get { return Rec.HasValue ? Rec.Value.ToString() : "-"; }
        }

        public string TecText
        {
            get { return Tec.HasValue ? Tec.Value.ToString() : "-"; }
        }

        public string EccText
        {
            get { return ErrCapture.HasValue ? ErrCapture.Value.ToString("X2") : "-"; }
        }

        public string Verdict
        {
            get
            {
                if (Frames < 0) return "初始化失败";
                if (Candidate) return "疑似匹配（收到完整帧且无错误）";
                if (Frames == 0) return "无帧";
                return "有帧但错误计数异常";
            }
        }
    }

    /// <summary>
    /// 分析仪自身诊断：板卡信息、控制器状态、单通道环回、波特率侦测。
    /// 这些方法直接操作 ControlCAN.dll，调用前必须停止该通道的托管接收循环，避免两个线程同时 Receive。
    /// </summary>
    public static class CanDiagnostics
    {
        private const uint Ok = ControlCanNative.StatusOk;

        public static VciBoardInfo? ReadBoardInfo(CanDevice device)
        {
            if (device == null || !device.IsOpen) return null;
            var info = new VciBoardInfo
            {
                SerialNumber = string.Empty,
                HwType = string.Empty,
                Reserved = new ushort[4]
            };
            return ControlCanNative.VCI_ReadBoardInfo(device.DevType, device.DevIndex, ref info) == Ok
                ? info
                : (VciBoardInfo?)null;
        }

        public static VciCanStatus? ReadCanStatus(CanDevice device, uint channel)
        {
            if (device == null || !device.IsOpen) return null;
            var status = new VciCanStatus();
            return ControlCanNative.VCI_ReadCANStatus(device.DevType, device.DevIndex, channel, ref status) == Ok
                ? status
                : (VciCanStatus?)null;
        }

        public static VciErrInfo? ReadErrInfo(CanDevice device, uint channel)
        {
            if (device == null || !device.IsOpen) return null;
            var info = new VciErrInfo { PassiveErrData = new byte[3] };
            return ControlCanNative.VCI_ReadErrInfo(device.DevType, device.DevIndex, channel, ref info) == Ok
                ? info
                : (VciErrInfo?)null;
        }

        /// <summary>
        /// 单通道内部环回自测：把通道临时置为 Mode=2（自测/环回），发 N 帧并校验自发自收。
        /// 环回由 CAN 控制器内部完成，不需要外部接线或第二个节点。
        /// 结束后通道处于 Reset 状态，调用方负责恢复原配置。
        /// </summary>
        public static LoopbackResult LoopbackSelfTest(CanDevice device, uint channel, BaudRateItem baud,
            int frameCount = 5, int timeoutMs = 1500)
        {
            if (device == null || !device.IsOpen) return LoopbackResult.Fail("设备未打开");
            if (baud == null) return LoopbackResult.Fail("未指定测试波特率");

            uint type = device.DevType;
            uint index = device.DevIndex;
            var watch = Stopwatch.StartNew();

            try
            {
                ControlCanNative.VCI_ResetCAN(type, index, channel);

                var config = new VciInitConfig
                {
                    AccCode = 0,
                    AccMask = 0xFFFFFFFF,
                    Reserved = 0,
                    Filter = 0,
                    Timing0 = baud.Timing0,
                    Timing1 = baud.Timing1,
                    Mode = 2 // 2 = 自测（内部环回，无需 ACK）
                };

                if (ControlCanNative.VCI_InitCAN(type, index, channel, ref config) != Ok)
                    return LoopbackResult.Fail("VCI_InitCAN（环回模式）失败");
                if (ControlCanNative.VCI_StartCAN(type, index, channel) != Ok)
                    return LoopbackResult.Fail("VCI_StartCAN 失败");

                ControlCanNative.VCI_ClearBuffer(type, index, channel);

                // 构造可逐帧识别的测试报文：标准帧，ID=0x700+i，数据首字节=序号
                var sends = new VciCanObj[frameCount];
                for (int i = 0; i < frameCount; i++)
                {
                    var obj = new VciCanObj
                    {
                        Id = 0x700u + (uint)i,
                        TimeFlag = 0,
                        SendType = 1, // 单次发送，失败不自动重发，避免无 ACK 时卡住
                        RemoteFlag = 0,
                        ExternFlag = 0,
                        DataLen = 8,
                        Data = new byte[8],
                        Reserved = new byte[3]
                    };
                    for (int b = 0; b < 8; b++) obj.Data[b] = (byte)((i * 17 + b * 3) & 0xFF);
                    sends[i] = obj;
                }

                uint sent = ControlCanNative.VCI_Transmit(type, index, channel, sends, (uint)frameCount);

                // 收集环回回来的帧
                var got = new Dictionary<uint, byte[]>();
                var buffer = NewBuffer(64);
                int deadline = Environment.TickCount + timeoutMs;

                while (Environment.TickCount < deadline && got.Count < frameCount)
                {
                    uint n = ControlCanNative.VCI_Receive(type, index, channel, buffer, (uint)buffer.Length, 60);
                    if (n == 0xFFFFFFFF) break; // 设备错误/掉线
                    if (n == 0) continue;

                    int limit = Math.Min((int)n, buffer.Length);
                    for (int i = 0; i < limit; i++)
                    {
                        var obj = buffer[i];
                        if (obj.ExternFlag != 0 || obj.RemoteFlag != 0) continue;
                        if (obj.Id < 0x700 || obj.Id > 0x700u + frameCount - 1) continue;
                        var data = new byte[Math.Min((int)obj.DataLen, 8)];
                        if (obj.Data != null) Array.Copy(obj.Data, data, data.Length);
                        got[obj.Id] = data;
                    }
                }

                int matched = 0;
                for (int i = 0; i < frameCount; i++)
                {
                    byte[] data;
                    if (!got.TryGetValue(0x700u + (uint)i, out data) || data.Length < 8) continue;

                    bool same = true;
                    for (int b = 0; b < 8; b++)
                    {
                        if (data[b] != (byte)((i * 17 + b * 3) & 0xFF)) { same = false; break; }
                    }
                    if (same) matched++;
                }

                watch.Stop();
                return new LoopbackResult
                {
                    Sent = (int)sent,
                    Received = got.Count,
                    Matched = matched,
                    ElapsedMs = watch.ElapsedMilliseconds,
                    Ok = matched == frameCount && sent == frameCount,
                    Message = matched == frameCount
                        ? string.Format("环回通过：发送 {0} 帧，全部原样收回，用时 {1} ms", frameCount, watch.ElapsedMilliseconds)
                        : string.Format("环回异常：发送 {0}，收回 {1}，内容匹配 {2}/{3}", sent, got.Count, matched, frameCount)
                };
            }
            catch (Exception ex)
            {
                watch.Stop();
                return LoopbackResult.Fail("异常：" + ex.Message);
            }
            finally
            {
                try { ControlCanNative.VCI_ResetCAN(type, index, channel); } catch { }
            }
        }

        /// <summary>
        /// 单通道外部环回：正常模式下逐帧发送并监听一小段时间，统计「自己发出的报文有没有被收回来」。
        /// 与内部环回（Mode=2，芯片内部自发自收，不接线也能过）不同，这一项依赖外部总线：
        /// 需要有另一个节点在总线上应答/回显，未接线或总线上没有节点时收不到帧，且 TEC 会因无 ACK 增长。
        /// </summary>
        public static LoopbackResult ExternalLoopbackTest(CanDevice device, uint channel, BaudRateItem baud,
            int frameCount = 5, int listenMs = 200)
        {
            if (device == null || !device.IsOpen) return LoopbackResult.Fail("设备未打开");
            if (baud == null) return LoopbackResult.Fail("未指定测试波特率");

            uint type = device.DevType;
            uint index = device.DevIndex;
            var watch = Stopwatch.StartNew();

            try
            {
                ControlCanNative.VCI_ResetCAN(type, index, channel);

                var config = new VciInitConfig
                {
                    AccCode = 0,
                    AccMask = 0xFFFFFFFF,
                    Reserved = 0,
                    Filter = 0,
                    Timing0 = baud.Timing0,
                    Timing1 = baud.Timing1,
                    Mode = 0 // 正常模式：必须由总线上其它节点给出 ACK
                };

                if (ControlCanNative.VCI_InitCAN(type, index, channel, ref config) != Ok)
                    return LoopbackResult.Fail("VCI_InitCAN（正常模式）失败");
                if (ControlCanNative.VCI_StartCAN(type, index, channel) != Ok)
                    return LoopbackResult.Fail("VCI_StartCAN 失败");

                ControlCanNative.VCI_ClearBuffer(type, index, channel);

                var before = ReadCanStatus(device, channel);
                int tecBefore = before.HasValue ? before.Value.RegTECounter : 0;

                var buffer = NewBuffer(64);
                int echoes = 0;
                int matched = 0;
                int sent = 0;

                for (int i = 0; i < frameCount; i++)
                {
                    uint frameId = 0x710u + (uint)i;

                    var obj = new VciCanObj
                    {
                        Id = frameId,
                        TimeFlag = 0,
                        SendType = 1, // 单次发送，不做自动重发
                        RemoteFlag = 0,
                        ExternFlag = 0,
                        DataLen = 8,
                        Data = new byte[8],
                        Reserved = new byte[3]
                    };
                    for (int b = 0; b < 8; b++) obj.Data[b] = (byte)((i * 29 + b * 7) & 0xFF);

                    if (ControlCanNative.VCI_Transmit(type, index, channel, new[] { obj }, 1) != 0) sent++;

                    // 每帧只监听 listenMs，等总线上有没有把这一帧送回来
                    int deadline = Environment.TickCount + listenMs;
                    bool gotThis = false;
                    while (Environment.TickCount < deadline)
                    {
                        uint n = ControlCanNative.VCI_Receive(type, index, channel, buffer, (uint)buffer.Length, 40);
                        if (n == 0xFFFFFFFF) break;
                        if (n == 0) continue;

                        int limit = Math.Min((int)n, buffer.Length);
                        for (int k = 0; k < limit; k++)
                        {
                            var rx = buffer[k];
                            if (rx.Id != frameId) continue;

                            echoes++;
                            bool same = true;
                            for (int b = 0; b < 8; b++)
                            {
                                if (rx.Data == null || rx.Data[b] != (byte)((i * 29 + b * 7) & 0xFF)) { same = false; break; }
                            }
                            if (same) matched++;
                            gotThis = true;
                            break;
                        }

                        if (gotThis) break;
                    }
                }

                var after = ReadCanStatus(device, channel);
                int tecAfter = after.HasValue ? after.Value.RegTECounter : 0;
                byte eccAfter = after.HasValue ? after.Value.RegECCapture : (byte)0;

                watch.Stop();
                return new LoopbackResult
                {
                    Sent = sent,
                    Received = echoes,
                    Matched = matched,
                    ElapsedMs = watch.ElapsedMilliseconds,
                    TecBefore = tecBefore,
                    TecAfter = tecAfter,
                    EccAfter = eccAfter,
                    Ok = matched == frameCount,
                    Message = matched == frameCount
                        ? string.Format("外部环回通过：发送 {0} 帧，全部收回，用时 {1} ms", frameCount, watch.ElapsedMilliseconds)
                        : string.Format("外部环回未通过：发送 {0} 帧，收回 {1} 帧，内容匹配 {2}/{3}", sent, echoes, matched, frameCount)
                };
            }
            catch (Exception ex)
            {
                watch.Stop();
                return LoopbackResult.Fail("异常：" + ex.Message);
            }
            finally
            {
                try { ControlCanNative.VCI_ResetCAN(type, index, channel); } catch { }
            }
        }

        /// <summary>
        /// 波特率侦测：在每个候选档位上以正常模式监听一小段时间，统计有效帧与错误寄存器。
        /// 总线上必须有其他节点正在以目标波特率通信（持续发帧），否则任何档位都收不到帧。
        /// 全部档位都会扫描，最后由调用方根据 Candidate 标记决定推荐项。
        /// </summary>
        public static List<BaudProbe> DetectBaud(CanDevice device, uint channel, IList<BaudRateItem> candidates,
            int listenMsPerBaud, Action<BaudProbe> onProbe, CancellationToken token)
        {
            var results = new List<BaudProbe>();
            if (device == null || !device.IsOpen || candidates == null) return results;

            uint type = device.DevType;
            uint index = device.DevIndex;
            var buffer = NewBuffer(100);

            foreach (var baud in candidates)
            {
                token.ThrowIfCancellationRequested();

                var probe = new BaudProbe { Baud = baud };

                try
                {
                    ControlCanNative.VCI_ResetCAN(type, index, channel);
                    Thread.Sleep(30);

                    var config = new VciInitConfig
                    {
                        AccCode = 0,
                        AccMask = 0xFFFFFFFF, // 全收，避免硬件滤波漏掉探测帧
                        Reserved = 0,
                        Filter = 0,
                        Timing0 = baud.Timing0,
                        Timing1 = baud.Timing1,
                        Mode = 0 // 正常模式
                    };

                    if (ControlCanNative.VCI_InitCAN(type, index, channel, ref config) != Ok ||
                        ControlCanNative.VCI_StartCAN(type, index, channel) != Ok)
                    {
                        probe.Candidate = false;
                        probe.Frames = -1; // 初始化失败标记
                    }
                    else
                    {
                        ControlCanNative.VCI_ClearBuffer(type, index, channel);

                        var watch = Stopwatch.StartNew();
                        while (watch.ElapsedMilliseconds < listenMsPerBaud)
                        {
                            token.ThrowIfCancellationRequested();

                            uint n = ControlCanNative.VCI_Receive(type, index, channel, buffer, (uint)buffer.Length, 60);
                            if (n == 0xFFFFFFFF) break;
                            if (n > 0) probe.Frames += (int)Math.Min(n, buffer.Length);
                        }

                        var status = ReadCanStatus(device, channel);
                        if (status.HasValue)
                        {
                            var s = status.Value;
                            probe.Rec = s.RegRECounter;
                            probe.Tec = s.RegTECounter;
                            probe.ErrCapture = s.RegECCapture;
                            probe.ErrInterrupt = s.ErrInterrupt;
                        }

                        // 有效波特率的典型特征：收到完整帧、错误捕获寄存器为 0、接收错误计数未累积到被动级
                        probe.Candidate = probe.Frames >= 2
                            && (!probe.ErrCapture.HasValue || probe.ErrCapture.Value == 0)
                            && (!probe.Rec.HasValue || probe.Rec.Value < 128);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    probe.Candidate = false;
                }

                results.Add(probe);
                var handler = onProbe;
                if (handler != null) handler(probe);

                // 档位之间留一点时间让控制器复位稳定，避免驱动在高频重配下拒绝后续 Init
                Thread.Sleep(30);
            }

            try { ControlCanNative.VCI_ResetCAN(type, index, channel); } catch { }

            return results;
        }

        private static VciCanObj[] NewBuffer(int size)
        {
            var buffer = new VciCanObj[size];
            for (int i = 0; i < size; i++)
            {
                buffer[i].Data = new byte[8];
                buffer[i].Reserved = new byte[3];
            }
            return buffer;
        }
    }
}
