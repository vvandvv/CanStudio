using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using CanStudio.Interop;

namespace CanStudio.Can
{
    /// <summary>报文来源，用于在接收列表里用颜色区分是谁发的。</summary>
    public enum FrameSource
    {
        None = 0,
        Manual = 1,   // 手动触发页的发送组（蓝）
        Replay = 2,   // 录制回放（橙）
        Program = 3,  // 程序回放（紫）
        Expect = 4    // 命中预期回复（红）
    }

    /// <summary>一条 CAN 报文（同时用于收发显示与导出）。</summary>
    public sealed class CanFrame : INotifyPropertyChanged
    {
        private static readonly Brush ManualBrush = Frozen(Color.FromRgb(0x25, 0x63, 0xEB));
        private static readonly Brush ReplayBrush = Frozen(Color.FromRgb(0xF5, 0x9E, 0x0B));
        private static readonly Brush ProgramBrush = Frozen(Color.FromRgb(0x8B, 0x5C, 0xF6));
        private static readonly Brush ExpectBrush = Frozen(Color.FromRgb(0xDC, 0x26, 0x26));

        private FrameSource _source;
        private int _repeat = 1;
        private double _cycleMs;

        public DateTime Time { get; set; }

        /// <summary>设备硬件时间戳（驱动置 TimeFlag=1 时有效），单位 0.1ms，从设备上电起计时。</summary>
        public uint HwTick { get; set; }

        /// <summary>本帧是否带有效硬件时间戳；false 时界面退回 PC 接收时间。</summary>
        public bool HasHwTime { get; set; }

        public uint Channel { get; set; }
        public string Dir { get; set; }
        public bool Extended { get; set; }
        public bool Remote { get; set; }
        public uint Id { get; set; }
        public byte[] Data { get; set; }
        public int Dlc { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        public CanFrame()
        {
            Dir = "RX";
            Data = new byte[0];
        }

        /// <summary>来源标记，变化时通知界面刷新颜色。</summary>
        public FrameSource Source
        {
            get { return _source; }
            set
            {
                if (_source == value) return;
                _source = value;
                Raise("Source");
                Raise("SourceText");
                Raise("SourceBrush");
            }
        }

        public string SourceText
        {
            get
            {
                switch (_source)
                {
                    case FrameSource.Manual: return "手动";
                    case FrameSource.Replay: return "回放";
                    case FrameSource.Program: return "程序";
                    case FrameSource.Expect: return "预期";
                    default: return string.Empty;
                }
            }
        }

        public Brush SourceBrush
        {
            get
            {
                switch (_source)
                {
                    case FrameSource.Manual: return ManualBrush;
                    case FrameSource.Replay: return ReplayBrush;
                    case FrameSource.Program: return ProgramBrush;
                    case FrameSource.Expect: return ExpectBrush;
                    default: return Brushes.Transparent;
                }
            }
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private void Raise(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }

        public string TimeText
        {
            // 硬件时标是 0.1ms 计数，除以 10000 得到秒（保留 4 位小数）；无硬件时标才用 PC 时间
            get
            {
                return HasHwTime
                    ? (HwTick / 10000.0).ToString("0.0000", CultureInfo.InvariantCulture)
                    : Time.ToString("HH:mm:ss.fff");
            }
        }

        public string IdText
        {
            get { return Extended ? Id.ToString("X8") : Id.ToString("X3"); }
        }

        public string FrameTypeText
        {
            get { return (Extended ? "扩展" : "标准") + (Remote ? "/远程" : ""); }
        }

        public string ChannelText
        {
            get { return "CH" + (Channel + 1); }
        }

        public string DataText
        {
            get
            {
                if (Data == null || Data.Length == 0) return string.Empty;
                return string.Join(" ", Data.Select(b => b.ToString("X2")));
            }
        }

        /// <summary>合并显示时同一 ID 累计出现的次数（1 表示没有合并）。</summary>
        public int Repeat
        {
            get { return _repeat; }
            set
            {
                if (_repeat == value) return;
                _repeat = value;
                Raise("RepeatText");
            }
        }

        /// <summary>与上一次同 ID 报文的间隔（毫秒），用来看周期抖动。</summary>
        public double CycleMs
        {
            get { return _cycleMs; }
            set
            {
                _cycleMs = value;
                Raise("CycleText");
            }
        }

        public string RepeatText
        {
            get { return _repeat > 1 ? _repeat.ToString() : string.Empty; }
        }

        public string CycleText
        {
            get { return _cycleMs > 0 ? _cycleMs.ToString("0") : string.Empty; }
        }

        /// <summary>把同 ID 的新帧合并进来：更新时间/数据，累计次数并记下周期。</summary>
        public void MergeFrom(CanFrame frame)
        {
            if (frame == null) return;

            if (HasHwTime && frame.HasHwTime)
            {
                // 硬件 tick 为 uint，unchecked 相减可正确处理约 4.97 天的计数回绕；1 tick = 0.1ms
                uint tickDelta = unchecked(frame.HwTick - HwTick);
                CycleMs = tickDelta / 10.0;
            }
            else
            {
                CycleMs = Math.Max(0, (frame.Time - Time).TotalMilliseconds);
            }

            Time = frame.Time;
            HwTick = frame.HwTick;
            HasHwTime = frame.HasHwTime;
            Data = frame.Data;
            Dlc = frame.Dlc;
            Source = frame.Source;
            Repeat = Repeat + 1;

            Raise("TimeText");
            Raise("DataText");
        }

        /// <summary>复制一份用于合并显示，避免改动 _frames 里的原始记录。</summary>
        public CanFrame CloneForTrace()
        {
            return new CanFrame
            {
                Time = Time,
                HwTick = HwTick,
                HasHwTime = HasHwTime,
                Channel = Channel,
                Dir = Dir,
                Extended = Extended,
                Remote = Remote,
                Id = Id,
                Data = Data,
                Dlc = Dlc,
                Source = Source
            };
        }

        public string ToCsv()
        {
            return string.Format("{0},{1},{2},{3},{4},{5},\"{6}\"",
                Time.ToString("HH:mm:ss.fff"), Channel + 1, Dir, FrameTypeText, IdText, Dlc, DataText);
        }

        /// <summary>转换为驱动需要的结构体。</summary>
        public VciCanObj ToVciObject()
        {
            var obj = new VciCanObj();
            obj.Id = Id;
            obj.TimeFlag = 0;
            obj.SendType = 0;
            obj.RemoteFlag = (byte)(Remote ? 1 : 0);
            obj.ExternFlag = (byte)(Extended ? 1 : 0);
            obj.DataLen = (byte)Math.Min(Dlc, 8);
            obj.Data = new byte[8];
            obj.Reserved = new byte[3];
            if (Data != null)
            {
                int count = Math.Min(Data.Length, 8);
                for (int i = 0; i < count; i++) obj.Data[i] = Data[i];
            }
            return obj;
        }
    }
}
