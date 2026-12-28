using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CanStudio.Can
{
    /// <summary>基于 ISO-TP（ISO 15765-2）的简单 UDS 客户端，支持单帧/多帧发送与响应组包。</summary>
    public sealed class UdsClient
    {
        private const byte Padding = 0xAA;

        private readonly SemaphoreSlim _oneAtATime = new SemaphoreSlim(1, 1);
        private readonly List<byte> _rxBuffer = new List<byte>();
        private readonly ManualResetEventSlim _flowControlReceived = new ManualResetEventSlim(false);
        private volatile TaskCompletionSource<byte[]> _pending;
        private int _expectedLength;

        public uint TxId { get; set; }
        public uint RxId { get; set; }
        public bool ExtendedId { get; set; }
        public uint Channel { get; set; }
        public Func<CanFrame, bool> Transmit { get; set; }

        public UdsClient()
        {
            TxId = 0x7E0;
            RxId = 0x7E8;
        }

        /// <summary>由接收线程调用，喂入总线上的报文。</summary>
        public void OnRx(CanFrame frame)
        {
            if (frame == null) return;
            if (frame.Id != RxId) return;
            if (frame.Extended != ExtendedId) return;

            var data = frame.Data;
            if (data == null || data.Length == 0) return;

            int type = data[0] >> 4;
            var pending = _pending;

            switch (type)
            {
                case 0: // 单帧
                {
                    int length = data[0] & 0x0F;
                    if (length <= 0 || 1 + length > data.Length) return;
                    var payload = new byte[length];
                    Array.Copy(data, 1, payload, 0, length);
                    if (pending != null) pending.TrySetResult(payload);
                    break;
                }
                case 1: // 首帧
                {
                    if (data.Length < 8) return;
                    int total = ((data[0] & 0x0F) << 8) | data[1];
                    lock (_rxBuffer)
                    {
                        _expectedLength = total;
                        _rxBuffer.Clear();
                        for (int i = 2; i < 8; i++) _rxBuffer.Add(data[i]);
                    }
                    // 回送流控：继续发送（BS=0，STmin=0）
                    SendRawFrame(new byte[] { 0x30, 0x00, 0x00, Padding, Padding, Padding, Padding, Padding });
                    break;
                }
                case 2: // 连续帧
                {
                    byte[] complete = null;
                    lock (_rxBuffer)
                    {
                        for (int i = 1; i < 8; i++) _rxBuffer.Add(data[i]);
                        if (_expectedLength > 0 && _rxBuffer.Count >= _expectedLength)
                        {
                            complete = _rxBuffer.Take(_expectedLength).ToArray();
                            _rxBuffer.Clear();
                        }
                    }
                    if (complete != null && pending != null) pending.TrySetResult(complete);
                    break;
                }
                case 3: // 流控帧（来自 ECU，允许我们继续发）
                    _flowControlReceived.Set();
                    break;
            }
        }

        /// <summary>发送一次 UDS 请求并等待响应；遇到 NRC 0x78（responsePending）时自动续等。</summary>
        public async Task<byte[]> RequestAsync(byte[] payload, int timeoutMs, CancellationToken token)
        {
            if (payload == null || payload.Length == 0) throw new ArgumentException("请求内容为空");
            if (Transmit == null) throw new InvalidOperationException("未绑定发送通道");

            await _oneAtATime.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending = tcs;
                lock (_rxBuffer)
                {
                    _rxBuffer.Clear();
                    _expectedLength = 0;
                }

                await Task.Run(() => SendRequest(payload), token).ConfigureAwait(false);

                while (true)
                {
                    int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0) throw new TimeoutException("等待 UDS 响应超时（" + timeoutMs + " ms）");

                    var message = await AwaitWithTimeout(tcs.Task, remaining, token).ConfigureAwait(false);

                    if (message.Length >= 3 && message[0] == 0x7F && message[2] == 0x78)
                    {
                        // 响应挂起，重置等待窗口
                        deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                        tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _pending = tcs;
                        continue;
                    }

                    return message;
                }
            }
            finally
            {
                _pending = null;
                _oneAtATime.Release();
            }
        }

        private static async Task<byte[]> AwaitWithTimeout(Task<byte[]> task, int timeoutMs, CancellationToken token)
        {
            var delay = Task.Delay(timeoutMs);
            var completed = await Task.WhenAny(task, delay).ConfigureAwait(false);
            if (completed != task)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("等待 UDS 响应超时（" + timeoutMs + " ms）");
            }
            return await task.ConfigureAwait(false);
        }

        private void SendRequest(byte[] payload)
        {
            if (payload.Length <= 7)
            {
                var frame = NewDataFrame();
                frame[0] = (byte)payload.Length;
                Array.Copy(payload, 0, frame, 1, payload.Length);
                SendRawFrame(frame);
                return;
            }

            // 首帧：12 位长度 + 前 6 字节
            var first = NewDataFrame();
            first[0] = (byte)(0x10 | ((payload.Length >> 8) & 0x0F));
            first[1] = (byte)(payload.Length & 0xFF);
            Array.Copy(payload, 0, first, 2, 6);

            _flowControlReceived.Reset();
            SendRawFrame(first);
            _flowControlReceived.Wait(1000);

            int position = 6;
            byte sequence = 1;
            while (position < payload.Length)
            {
                var frame = NewDataFrame();
                frame[0] = (byte)(0x20 | (sequence & 0x0F));
                int count = Math.Min(7, payload.Length - position);
                Array.Copy(payload, position, frame, 1, count);
                position += count;
                sequence++;

                SendRawFrame(frame);
                Thread.Sleep(2);
            }
        }

        private static byte[] NewDataFrame()
        {
            var frame = new byte[8];
            for (int i = 0; i < frame.Length; i++) frame[i] = Padding;
            return frame;
        }

        private void SendRawFrame(byte[] data)
        {
            var transmit = Transmit;
            if (transmit == null) return;

            var frame = new CanFrame();
            frame.Time = DateTime.Now;
            frame.Channel = Channel;
            frame.Dir = "TX";
            frame.Extended = ExtendedId;
            frame.Remote = false;
            frame.Id = TxId;
            frame.Data = data;
            frame.Dlc = data.Length;

            transmit(frame);
        }
    }
}
