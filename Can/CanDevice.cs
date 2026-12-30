using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CanStudio.Interop;

namespace CanStudio.Can
{
    /// <summary>一块 USBCAN 设备，负责打开/关闭以及各通道的初始化与发送。</summary>
    public sealed class CanDevice : IDisposable
    {
        private readonly Dictionary<uint, CanChannel> _channels = new Dictionary<uint, CanChannel>();

        public uint DevType { get; private set; }
        public uint DevIndex { get; private set; }
        public bool IsOpen { get; private set; }

        public CanDevice(uint devType, uint devIndex)
        {
            DevType = devType;
            DevIndex = devIndex;
        }

        public bool Open()
        {
            if (IsOpen) return true;
            if (ControlCanNative.VCI_OpenDevice(DevType, DevIndex, 0) != ControlCanNative.StatusOk) return false;
            IsOpen = true;
            return true;
        }

        public CanChannel InitChannel(uint index, byte timing0, byte timing1, byte filterEnable, uint accCode, uint accMask, byte mode)
        {
            var config = new VciInitConfig();
            config.AccCode = accCode;
            config.AccMask = accMask;
            config.Reserved = 0;
            config.Filter = filterEnable;
            config.Timing0 = timing0;
            config.Timing1 = timing1;
            config.Mode = mode;

            if (ControlCanNative.VCI_InitCAN(DevType, DevIndex, index, ref config) != ControlCanNative.StatusOk)
                return null;

            var channel = new CanChannel(this, index);
            _channels[index] = channel;
            return channel;
        }

        public bool StartChannel(uint index)
        {
            return ControlCanNative.VCI_StartCAN(DevType, DevIndex, index) == ControlCanNative.StatusOk;
        }

        /// <summary>停止某通道的托管接收循环（诊断页重配通道前调用，避免两个线程同时 VCI_Receive）。</summary>
        public void StopReceiveLoop(uint index)
        {
            CanChannel channel;
            if (_channels.TryGetValue(index, out channel)) channel.Stop();
        }

        public int Transmit(uint index, VciCanObj[] frames, int count)
        {
            if (frames == null || count <= 0) return 0;
            return (int)ControlCanNative.VCI_Transmit(DevType, DevIndex, index, frames, (uint)count);
        }

        public void Dispose()
        {
            foreach (var channel in _channels.Values) channel.Stop();
            _channels.Clear();
            if (IsOpen)
            {
                ControlCanNative.VCI_CloseDevice(DevType, DevIndex);
                IsOpen = false;
            }
        }
    }

    /// <summary>单通道接收循环。</summary>
    public sealed class CanChannel
    {
        private readonly CanDevice _device;
        private CancellationTokenSource _cts;
        private Task _task;

        public uint Index { get; private set; }
        public event Action<CanFrame> Received;

        internal CanChannel(CanDevice device, uint index)
        {
            _device = device;
            Index = index;
        }

        public void Start()
        {
            Stop();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _task = Task.Run(() => Loop(token));
        }

        public void Stop()
        {
            var cts = _cts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                _cts = null;
            }
        }

        private void Loop(CancellationToken token)
        {
            const int bufferSize = 100;
            var buffer = new VciCanObj[bufferSize];
            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i].Data = new byte[8];
                buffer[i].Reserved = new byte[3];
            }

            while (!token.IsCancellationRequested)
            {
                uint count;
                try
                {
                    count = ControlCanNative.VCI_Receive(_device.DevType, _device.DevIndex, Index, buffer, bufferSize, 50);
                }
                catch
                {
                    return;
                }

                if (count == 0 || count == 0xFFFFFFFF) continue;

                var handler = Received;
                if (handler == null) continue;

                int limit = (int)Math.Min(count, bufferSize);
                for (int i = 0; i < limit; i++)
                {
                    handler(ToFrame(buffer[i]));
                }
            }
        }

        private CanFrame ToFrame(VciCanObj obj)
        {
            int dlc = Math.Min((int)obj.DataLen, 8);
            bool remote = obj.RemoteFlag == 1;

            byte[] data;
            if (remote || dlc <= 0)
            {
                data = new byte[0];
            }
            else
            {
                data = new byte[dlc];
                Array.Copy(obj.Data, data, dlc);
            }

            var frame = new CanFrame();
            frame.Time = DateTime.Now;
            // 驱动在 TimeFlag=1 时给出设备硬件时标（0.1ms，上电起计时）；优先用它做列表时间与周期
            if (obj.TimeFlag != 0)
            {
                frame.HasHwTime = true;
                frame.HwTick = obj.TimeStamp;
            }
            frame.Channel = Index;
            frame.Dir = "RX";
            frame.Extended = obj.ExternFlag == 1;
            frame.Remote = remote;
            frame.Id = obj.Id;
            frame.Data = data;
            frame.Dlc = dlc;
            return frame;
        }
    }
}
