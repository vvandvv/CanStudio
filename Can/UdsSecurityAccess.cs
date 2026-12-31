using System;

namespace CanStudio.Can
{
    /// <summary>
    /// 厂商 SecurityAccess（0x27）种子/密钥算法：TEA-32。
    /// 明文块 = [种子(4 字节大端) | 工具ID(0x00F1 放高 16 位) | 0 | 0]，
    /// 前 8 字节、后 8 字节各用同一套 128 位密钥 TEA 加密，输出 16 字节大端密钥。
    /// 算法取自 D760 TVII 工程 platform/Diagnosis/encryption/encryption.c。
    /// </summary>
    public static class UdsSecurityAccess
    {
        /// <summary>level 7（扩展会话 / 标定读写）。</summary>
        public static readonly uint[] ExtendedKeys = { 0x17026870u, 0x67868467u, 0x58605A63u, 0x58585301u };

        /// <summary>level 5（编程会话，本车型 ECU 实际未启用）。</summary>
        public static readonly uint[] ProgramKeys = { 0x17026870u, 0x67868467u, 0x59594A43u, 0x544A5802u };

        /// <summary>按 4 字节种子算出 16 字节密钥。</summary>
        public static byte[] ComputeKey(byte[] seed, uint[] table, ushort toolId)
        {
            if (seed == null || seed.Length != 4) throw new ArgumentException("种子必须是 4 字节");
            if (table == null || table.Length != 4) throw new ArgumentException("密钥表必须是 4 个字");

            uint word0 = ((uint)seed[0] << 24) | ((uint)seed[1] << 16) | ((uint)seed[2] << 8) | seed[3];
            uint word1 = (uint)toolId << 16;

            var block = new[] { word0, word1, 0u, 0u };
            Encrypt(block, 0, table);
            Encrypt(block, 2, table);

            var key = new byte[16];
            for (int i = 0; i < 4; i++)
            {
                key[i * 4] = (byte)(block[i] >> 24);
                key[i * 4 + 1] = (byte)(block[i] >> 16);
                key[i * 4 + 2] = (byte)(block[i] >> 8);
                key[i * 4 + 3] = (byte)block[i];
            }

            return key;
        }

        /// <summary>TEA 加密两个 32 位字（v[offset]、v[offset+1]），32 轮。</summary>
        private static void Encrypt(uint[] v, int offset, uint[] k)
        {
            uint v0 = v[offset];
            uint v1 = v[offset + 1];
            uint sum = 0;
            const uint Delta = 0x9E3779B9u;

            for (uint round = 0; round < 32; round++)
            {
                sum += Delta;
                v0 += ((v1 << 4) + k[0]) ^ (v1 + sum) ^ ((v1 >> 5) + k[1]);
                v1 += ((v0 << 4) + k[2]) ^ (v0 + sum) ^ ((v0 >> 5) + k[3]);
            }

            v[offset] = v0;
            v[offset + 1] = v1;
        }
    }
}
