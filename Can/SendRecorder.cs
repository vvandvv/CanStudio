using System;
using System.IO;
using System.Text;

namespace CanStudio.Can
{
    /// <summary>
    /// 录制手动发送（蓝色标）的过程：每发一帧记一条，dt_ms 是与上一帧的间隔。
    /// 文件格式与回放 CSV 一致：dt_ms,ch,id,ext,rtr,dlc,data
    /// </summary>
    public sealed class SendRecorder : IDisposable
    {
        private StreamWriter _writer;
        private DateTime _last;
        private long _count;

        public string FilePath { get; private set; }

        public long Count
        {
            get { return _count; }
        }

        private SendRecorder(string path)
        {
            FilePath = path;
        }

        public static SendRecorder Create(string path)
        {
            var recorder = new SendRecorder(path);
            recorder._writer = new StreamWriter(path, false, new UTF8Encoding(false));
            recorder._writer.NewLine = "\n";
            recorder._writer.WriteLine("dt_ms,ch,id,ext,rtr,dlc,data");
            recorder._writer.Flush();
            return recorder;
        }

        public void Write(CanFrame frame)
        {
            if (_writer == null || frame == null) return;

            var stamp = frame.Time == default(DateTime) ? DateTime.Now : frame.Time;

            long dt = 0;
            if (_last != default(DateTime))
            {
                dt = (long)Math.Round((stamp - _last).TotalMilliseconds);
                if (dt < 0) dt = 0;
            }
            _last = stamp;

            _writer.WriteLine(string.Format("{0},{1},{2},{3},{4},{5},{6}",
                dt,
                frame.Channel + 1,
                frame.IdText,
                frame.Extended ? 1 : 0,
                frame.Remote ? 1 : 0,
                frame.Dlc,
                frame.DataText));

            _count++;
            if (_count % 20 == 0) _writer.Flush();
        }

        public void Dispose()
        {
            if (_writer == null) return;

            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch
            {
                // 关闭失败不影响程序退出
            }

            _writer = null;
        }
    }
}
