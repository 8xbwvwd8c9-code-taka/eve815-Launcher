using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EveLauncher
{
    /// <summary>
    /// Sprite 散檔吃檔合併器：掃描 client_dir\sprite_patch\ 下的資源檔
    /// （.tbt / .img / .png / .spr 等），以「附加合併」方式寫入
    /// client_dir\Sprite.idx 與 Sprite.pak。
    ///
    /// Sprite*.idx/.pak 為無加密純格式：
    ///   idx = u32 count + N × (u32 offset, char[20] name, u32 size)，依 name 小寫排序供二分搜尋
    ///   pak = 各檔案內容依 offset 直接串接
    /// 吃檔語意：同名條目覆寫（新資料附加於 pak 尾端、idx 指向新 offset），
    /// 其餘條目原封不動——不更動玩家端既有資產，無 downgrade 風險。
    /// 每次啟動遊戲前呼叫，冪等（已合併且內容相同的檔案會跳過）。
    /// </summary>
    internal static class SpriteEat
    {
        private const int MaxPakNameBytes = 19;
        private const int PakNameFieldBytes = MaxPakNameBytes + 1;
        private const string PatchDirName = "sprite_patch";
        private const string TargetIdxName = "Sprite.idx";
        private const string TargetPakName = "Sprite.pak";

        internal struct SpriteEntry
        {
            public string Name;
            public uint Offset;
            public uint Size;
        }

        public static List<SpriteEntry> ReadIdx(string idxPath)
        {
            byte[] raw = File.ReadAllBytes(idxPath);
            if (raw.Length < 4)
                throw new InvalidDataException("Sprite.idx 長度異常：" + raw.Length);

            uint count = BitConverter.ToUInt32(raw, 0);
            int payloadLen = raw.Length - 4;
            if ((long)count * 28L > payloadLen)
                throw new InvalidDataException("Sprite.idx 筆數與長度不符：" + count);

            var list = new List<SpriteEntry>((int)count);
            int pos = 4;
            for (uint i = 0; i < count; i++)
            {
                uint offset = BitConverter.ToUInt32(raw, pos);
                string name = null;
                for (int j = 0; j < MaxPakNameBytes; j++)
                {
                    byte b = raw[pos + 4 + j];
                    if (b == 0) break;
                    name = (name ?? "") + (char)b;
                }
                uint size = BitConverter.ToUInt32(raw, pos + 24);
                list.Add(new SpriteEntry { Name = name ?? "", Offset = offset, Size = size });
                pos += 28;
            }
            return list;
        }

        private static void WriteIdx(string path, List<SpriteEntry> entries)
        {
            var sorted = new List<SpriteEntry>(entries);
            sorted.Sort(delegate (SpriteEntry a, SpriteEntry b)
            {
                return string.CompareOrdinal(a.Name.ToLowerInvariant(), b.Name.ToLowerInvariant());
            });

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((uint)sorted.Count);
                foreach (SpriteEntry e in sorted)
                {
                    byte[] nameBytes = Encoding.ASCII.GetBytes(e.Name ?? "");
                    if (nameBytes.Length > MaxPakNameBytes) nameBytes = new byte[MaxPakNameBytes];
                    var padded = new byte[PakNameFieldBytes];
                    Buffer.BlockCopy(nameBytes, 0, padded, 0, nameBytes.Length);
                    bw.Write(e.Offset);
                    bw.Write(padded);
                    bw.Write(e.Size);
                }
            }
        }

        private static byte[] ReadPakSlice(string pakPath, uint offset, uint size)
        {
            using (var fs = new FileStream(pakPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                var buf = new byte[size];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = fs.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read != buf.Length)
                    throw new IOException("pak 讀取不完整：offset=" + offset + " size=" + size);
                return buf;
            }
        }

        /// <summary>
        /// 掃描 sprite_patch 目錄並合併進 Sprite.idx/Sprite.pak。
        /// 回傳實際寫入（新增或更新）的檔案數；0 表示無需異動。
        /// </summary>
        public static int MergePatchDir(string clientDir)
        {
            if (string.IsNullOrEmpty(clientDir)) return 0;
            string patchDir = Path.Combine(clientDir, PatchDirName);
            if (!Directory.Exists(patchDir)) return 0;

            string idxPath = Path.Combine(clientDir, TargetIdxName);
            string pakPath = Path.Combine(clientDir, TargetPakName);
            if (!File.Exists(idxPath) || !File.Exists(pakPath))
            {
                Logger.Warn("找不到 Sprite.idx 或 Sprite.pak，略過 sprite_patch 吃檔");
                return 0;
            }

            // 收集可吃檔案：僅頂層一般檔、ASCII 名稱 ≤19 bytes
            var pending = new List<KeyValuePair<string, string>>();
            foreach (string full in Directory.GetFiles(patchDir))
            {
                string name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(name) || Encoding.ASCII.GetByteCount(name) > MaxPakNameBytes) continue;
                bool ascii = true;
                foreach (char c in name)
                    if (c < 0x20 || c > 0x7E) { ascii = false; break; }
                if (!ascii) continue;
                pending.Add(new KeyValuePair<string, string>(name, full));
            }
            if (pending.Count == 0) return 0;

            List<SpriteEntry> entries = ReadIdx(idxPath);
            var byName = new Dictionary<string, SpriteEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (SpriteEntry e in entries)
                if (!string.IsNullOrEmpty(e.Name) && !byName.ContainsKey(e.Name))
                    byName[e.Name] = e;

            // 判定需要寫入的項目（新檔或內容有變）
            var toWrite = new List<KeyValuePair<string, byte[]>>();
            foreach (KeyValuePair<string, string> kv in pending)
            {
                byte[] data = File.ReadAllBytes(kv.Value);
                SpriteEntry old;
                if (byName.TryGetValue(kv.Key, out old) && old.Size == (uint)data.Length)
                {
                    byte[] cur = ReadPakSlice(pakPath, old.Offset, old.Size);
                    if (BytesEqual(cur, data)) continue;   // 已是最新，跳過
                }
                toWrite.Add(new KeyValuePair<string, byte[]>(kv.Key, data));
            }
            if (toWrite.Count == 0) return 0;

            Logger.Info("Sprite 吃檔：將 " + toWrite.Count + " 個 sprite_patch 檔案合併進 Sprite.idx / Sprite.pak");

            string pakTmp = pakPath + ".spriteat.tmp";
            string idxTmp = idxPath + ".spriteat.tmp";
            string pakBak = pakPath + ".spriteat.bak";
            string idxBak = idxPath + ".spriteat.bak";
            TryDelete(pakTmp); TryDelete(idxTmp); TryDelete(pakBak); TryDelete(idxBak);

            var merged = new List<SpriteEntry>(entries);
            try
            {
                using (var fs = new FileStream(pakTmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    // 1) 複製原 pak 全部內容
                    using (var src = new FileStream(pakPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        byte[] buf = new byte[4 * 1024 * 1024];
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                            fs.Write(buf, 0, n);
                    }
                    // 2) 附加新/更新檔案
                    foreach (KeyValuePair<string, byte[]> kv in toWrite)
                    {
                        uint newOffset = (uint)fs.Position;
                        fs.Write(kv.Value, 0, kv.Value.Length);
                        var ne = new SpriteEntry { Name = kv.Key, Offset = newOffset, Size = (uint)kv.Value.Length };
                        // 移除同名舊條目再加入
                        for (int i = merged.Count - 1; i >= 0; i--)
                            if (string.Equals(merged[i].Name, kv.Key, StringComparison.OrdinalIgnoreCase))
                                merged.RemoveAt(i);
                        merged.Add(ne);
                    }
                }

                WriteIdx(idxTmp, merged);

                if (File.Exists(pakBak)) TryDelete(pakBak);
                if (File.Exists(idxBak)) TryDelete(idxBak);
                File.Replace(pakTmp, pakPath, pakBak);
                try
                {
                    File.Replace(idxTmp, idxPath, idxBak);
                }
                catch
                {
                    // idx 失敗時嘗試還原 pak
                    if (File.Exists(pakBak)) File.Replace(pakBak, pakPath, null);
                    throw;
                }
                TryDelete(pakBak);
                TryDelete(idxBak);
            }
            catch
            {
                TryDelete(pakTmp);
                TryDelete(idxTmp);
                if (File.Exists(pakBak)) { try { File.Replace(pakBak, pakPath, null); } catch { } }
                if (File.Exists(idxBak)) { try { File.Replace(idxBak, idxPath, null); } catch { } }
                throw;
            }
            return toWrite.Count;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
