using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace EveLauncher
{
    /// <summary>
    /// 客戶端吃檔合併器：將吞檔器套用到 text\ 下的更新檔（.html / .tbl 等）
    /// 直接以 Lineage 1 DES 加密合併進 client_dir\Text.idx 與 Text.pak。
    /// 僅處理 8-byte 完整區塊、尾端不足 8 bytes 保持明文，與 pak_reader.py / LinLogin.bin 完全一致。
    /// </summary>
    internal static class PakEat
    {
        private static readonly byte[] L1DesKey = { 0x7e, 0x20, 0x40, 0x22, 0x24, 0x5e, 0x24, 0x3c };
        private const int MaxPakNameBytes = 19;

        internal struct PakEntry
        {
            public string Name;
            public uint Offset;
            public uint Size;
        }

        public static byte[] L1DesTransform(byte[] data, bool decrypt)
        {
            if (data == null || data.Length == 0) return new byte[0];
            byte[] output = new byte[data.Length];
            Buffer.BlockCopy(data, 0, output, 0, data.Length);

            int full = data.Length & ~7;
            if (full == 0) return output;

            using (var des = new DESCryptoServiceProvider())
            {
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                des.Key = L1DesKey;
                using (ICryptoTransform xform = decrypt ? des.CreateDecryptor() : des.CreateEncryptor())
                {
                    xform.TransformBlock(data, 0, full, output, 0);
                }
            }
            return output;
        }

        public static List<PakEntry> ReadIdx(string idxPath)
        {
            byte[] raw = File.ReadAllBytes(idxPath);
            if (raw.Length < 4)
                throw new InvalidDataException("Text.idx 長度異常：" + raw.Length);

            uint count = BitConverter.ToUInt32(raw, 0);
            int payloadLen = raw.Length - 4;
            if ((long)count * 28L > payloadLen)
                throw new InvalidDataException("Text.idx 筆數與長度不符：" + count);

            byte[] payload = new byte[payloadLen];
            Buffer.BlockCopy(raw, 4, payload, 0, payloadLen);
            byte[] dec = L1DesTransform(payload, true);

            var list = new List<PakEntry>((int)count);
            for (int i = 0; i < (int)count; i++)
            {
                int off = i * 28;
                uint entryOffset = BitConverter.ToUInt32(dec, off);
                int nameLen = 0;
                while (nameLen < 20 && dec[off + 4 + nameLen] != 0)
                    nameLen++;
                string name = Encoding.ASCII.GetString(dec, off + 4, nameLen);
                uint entrySize = BitConverter.ToUInt32(dec, off + 24);
                list.Add(new PakEntry { Name = name, Offset = entryOffset, Size = entrySize });
            }
            return list;
        }

        public static int MergeTextFiles(string clientDir, IList<string> appliedRelativePaths)
        {
            if (string.IsNullOrEmpty(clientDir) || appliedRelativePaths == null || appliedRelativePaths.Count == 0)
                return 0;

            var toEat = new List<KeyValuePair<string, string>>();
            foreach (string rel in appliedRelativePaths)
            {
                if (string.IsNullOrEmpty(rel)) continue;
                string norm = rel.Replace('/', '\\').TrimStart('\\');
                if (!norm.StartsWith("text\\", StringComparison.OrdinalIgnoreCase)) continue;

                string fileName = Path.GetFileName(norm);
                if (string.IsNullOrEmpty(fileName)) continue;
                if (Encoding.UTF8.GetByteCount(fileName) != fileName.Length || fileName.Length > MaxPakNameBytes)
                {
                    Logger.Warn("吃檔跳過（檔名非 ASCII 或超過 19 字元）：" + fileName);
                    continue;
                }

                string fullPath = Path.Combine(clientDir, norm);
                if (File.Exists(fullPath))
                    toEat.Add(new KeyValuePair<string, string>(fileName, fullPath));
            }

            if (toEat.Count == 0) return 0;

            string idxPath = Path.Combine(clientDir, "Text.idx");
            string pakPath = Path.Combine(clientDir, "Text.pak");
            if (!File.Exists(idxPath) || !File.Exists(pakPath))
            {
                Logger.Warn("找不到 Text.idx 或 Text.pak，略過自動吃檔");
                return 0;
            }

            Logger.Info("自動吃檔：準備將 " + toEat.Count + " 個 text\\ 檔案合併進 Text.idx / Text.pak");

            List<PakEntry> origEntries = ReadIdx(idxPath);
            var merged = new Dictionary<string, PakEntry>(StringComparer.Ordinal);
            foreach (PakEntry e in origEntries)
                merged[e.Name.ToLowerInvariant()] = e;

            string pakTmp = pakPath + ".eat.tmp";
            string idxTmp = idxPath + ".eat.tmp";
            string pakBak = pakPath + ".eat.bak";
            string idxBak = idxPath + ".eat.bak";

            TryDelete(pakTmp);
            TryDelete(idxTmp);

            try
            {
                File.Copy(pakPath, pakTmp, true);
                using (var fs = new FileStream(pakTmp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    long curOffset = fs.Length;
                    fs.Seek(curOffset, SeekOrigin.Begin);

                    foreach (KeyValuePair<string, string> kv in toEat)
                    {
                        byte[] plain = File.ReadAllBytes(kv.Value);
                        byte[] enc = L1DesTransform(plain, false);
                        if (curOffset > uint.MaxValue)
                            throw new IOException("Text.pak 超過 4GB 上限");

                        fs.Write(enc, 0, enc.Length);
                        merged[kv.Key.ToLowerInvariant()] = new PakEntry
                        {
                            Name = kv.Key,
                            Offset = (uint)curOffset,
                            Size = (uint)enc.Length
                        };
                        curOffset += enc.Length;
                    }
                    fs.Flush();
                }

                var sorted = new List<PakEntry>(merged.Values);
                sorted.Sort((a, b) => string.CompareOrdinal(a.Name.ToLowerInvariant(), b.Name.ToLowerInvariant()));

                byte[] recBuf = new byte[sorted.Count * 28];
                for (int i = 0; i < sorted.Count; i++)
                {
                    PakEntry e = sorted[i];
                    int off = i * 28;
                    byte[] offBytes = BitConverter.GetBytes(e.Offset);
                    byte[] nameBytes = Encoding.ASCII.GetBytes(e.Name);
                    byte[] sizeBytes = BitConverter.GetBytes(e.Size);
                    Buffer.BlockCopy(offBytes, 0, recBuf, off, 4);
                    Buffer.BlockCopy(nameBytes, 0, recBuf, off + 4, nameBytes.Length);
                    Buffer.BlockCopy(sizeBytes, 0, recBuf, off + 24, 4);
                }

                byte[] idxEnc = L1DesTransform(recBuf, false);
                using (var ifs = new FileStream(idxTmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] countBytes = BitConverter.GetBytes((uint)sorted.Count);
                    ifs.Write(countBytes, 0, 4);
                    ifs.Write(idxEnc, 0, idxEnc.Length);
                    ifs.Flush();
                }

                TryDelete(pakBak);
                TryDelete(idxBak);

                File.Replace(pakTmp, pakPath, pakBak);
                try
                {
                    File.Replace(idxTmp, idxPath, idxBak);
                }
                catch
                {
                    if (File.Exists(pakBak))
                        File.Replace(pakBak, pakPath, null);
                    throw;
                }

                TryDelete(pakBak);
                TryDelete(idxBak);
                Logger.Info("自動吃檔完成：已合併 " + toEat.Count + " 筆（總索引 " + sorted.Count + " 筆）");
                return toEat.Count;
            }
            catch
            {
                TryDelete(pakTmp);
                TryDelete(idxTmp);
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
