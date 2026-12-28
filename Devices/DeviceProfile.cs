using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using CanStudio.Can;

namespace CanStudio.Devices
{
    /// <summary>单个通道的连接配置。</summary>
    public sealed class ChannelProfile
    {
        /// <summary>通道序号，从 1 开始。</summary>
        public int Index { get; set; } = 1;

        public bool Enabled { get; set; } = true;

        /// <summary>波特率名称，需与 CanCatalog.BaudRates 中的名称一致。</summary>
        public string Bitrate { get; set; } = "500 kbps";

        /// <summary>normal 或 listen（只听，不发送 ACK）。</summary>
        public string Mode { get; set; } = "normal";

        public bool FilterEnabled { get; set; }

        public string AccCode { get; set; } = "00000000";

        public string AccMask { get; set; } = "FFFFFFFF";

        [JsonIgnore]
        public bool IsListenOnly
        {
            get { return string.Equals(Mode, "listen", StringComparison.OrdinalIgnoreCase); }
        }
    }

    /// <summary>一个设备的连接配置，保存在 devices/设备名.json。</summary>
    public sealed class DeviceProfile
    {
        public string Name { get; set; }

        /// <summary>VCI 设备类型，例如 4 表示 USBCAN-II / CANalyst-II。</summary>
        public uint Type { get; set; }

        public uint Index { get; set; }

        public List<ChannelProfile> Channels { get; set; } = new List<ChannelProfile>();
    }

    /// <summary>设备配置文件的读写。</summary>
    public static class DeviceProfileStore
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static string FolderPath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "devices"); }
        }

        public static string PathFor(string deviceName)
        {
            var safe = Sanitize(deviceName);
            if (safe.Length == 0) safe = "device";
            return Path.Combine(FolderPath, safe + ".json");
        }

        /// <summary>载入设备配置；文件不存在时按默认值创建并写入。</summary>
        public static DeviceProfile LoadOrCreate(string deviceName, uint type, uint index, int channelCount)
        {
            var path = PathFor(deviceName);

            if (File.Exists(path))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<DeviceProfile>(File.ReadAllText(path), Options);
                    if (loaded != null)
                    {
                        if (string.IsNullOrWhiteSpace(loaded.Name)) loaded.Name = deviceName;
                        if (loaded.Channels == null) loaded.Channels = new List<ChannelProfile>();
                        Normalize(loaded);
                        return loaded;
                    }
                }
                catch
                {
                    // 文件损坏时退回默认配置，不影响程序启动
                }
            }

            var profile = CreateDefault(deviceName, type, index, channelCount);
            Save(profile);
            return profile;
        }

        public static void Save(DeviceProfile profile)
        {
            if (profile == null) return;
            try
            {
                Directory.CreateDirectory(FolderPath);
                File.WriteAllText(PathFor(profile.Name), JsonSerializer.Serialize(profile, Options));
            }
            catch
            {
                // 配置文件只用于持久化，写入失败不影响收发
            }
        }

        public static DeviceProfile CreateDefault(string deviceName, uint type, uint index, int channelCount)
        {
            if (channelCount < 1) channelCount = 1;

            var profile = new DeviceProfile();
            profile.Name = deviceName;
            profile.Type = type;
            profile.Index = index;

            for (int i = 1; i <= channelCount; i++)
            {
                var channel = new ChannelProfile();
                channel.Index = i;
                channel.Enabled = true;
                channel.Bitrate = "500 kbps";
                channel.Mode = "normal";
                profile.Channels.Add(channel);
            }

            return profile;
        }

        private static void Normalize(DeviceProfile profile)
        {
            foreach (var channel in profile.Channels)
            {
                if (channel.Index < 1) channel.Index = 1;
                if (CanCatalog.FindBaudRate(channel.Bitrate) == null) channel.Bitrate = "500 kbps";
                if (!string.Equals(channel.Mode, "listen", StringComparison.OrdinalIgnoreCase))
                {
                    channel.Mode = "normal";
                }
            }
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;

            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            return new string(chars).Trim('.', ' ');
        }
    }
}
