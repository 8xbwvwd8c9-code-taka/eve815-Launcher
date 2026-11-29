using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace EveLauncher
{
    /// <summary>
    /// FTP 差異更新器：拉 update.txt → md5 比對 → 斷點續傳 → 校驗 → 原子替換。
    /// 設計原則：任一檔校驗失敗絕不落地；整體失敗逆序回滾；失敗必須回顯，不靜默。
    /// </summary>
    internal static class FtpUpdater
    {
        private const string TempDirName = ".update";

        static FtpUpdater()
        {
            try
            {
                // 若啟用 FTPS (ftp_ssl=1)，確保啟用 TLS 1.2+
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch (Exception) { }
        }

        /// <summary>目前執行檔的完整路徑。</summary>
        internal static string SelfExePath
        {
            get
            {
                try { return Process.GetCurrentProcess().MainModule.FileName; }
                catch { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LinLauncher.exe"); }
            }
        }

        /// <summary>目前執行檔的檔名（用於自更新判斷；實際部署為 LinLauncher.exe）。</summary>
        internal static string SelfExeName
        {
            get
            {
                try { return Path.GetFileName(SelfExePath); }
                catch { return "LinLauncher.exe"; }
            }
        }

        internal sealed class Entry
        {
            public string File;       // 正規化後的客戶端相對路徑（Windows 反斜線）
            public string RemoteFile; // 遠端相對路徑（POSIX 斜線）
            public string Md5;
        }

        /// <summary>返回 true 表示有新版本且已應用（可能需要重啟自身）。</summary>
        public static bool Sync(Config cfg)
        {
            List<Entry> pending = CheckForUpdates(cfg);
            if (pending.Count == 0) return false;
            string pathFile = DownloadUpdates(cfg, pending, null);
            return Patcher.ApplyStagedUpdates(cfg, pathFile);
        }

        /// <summary>
        /// 只比對遠端清單與本地 md5，返回需要更新的檔案清單（不含已一致的）。
        /// update 關閉或沒配 FTP 時回傳空清單。不會下載任何檔案。
        /// </summary>
        public static List<Entry> CheckForUpdates(Config cfg)
        {
            var todo = new List<Entry>();
            if (!cfg.UpdateEnable)
            {
                Logger.Info("update.enable=0，跳過更新檢查");
                return todo;
            }
            if (string.IsNullOrEmpty(cfg.FtpHost))
            {
                Logger.Warn("update.enable=1 但 ftp_host 為空，跳過更新檢查");
                return todo;
            }

            string user;
            string pass = ResolveCredentials(cfg, out user);
            string baseUrl = BuildBaseFtpUrl(cfg);
            string manifestUrl = AppendFtpPath(baseUrl, NormalizeRemotePath(cfg.Manifest));

            string manifestPath = Path.Combine(Path.GetTempPath(),
                "EveLauncher.manifest." + Process.GetCurrentProcess().Id + ".tmp");
            try
            {
                FtpDownloadWithRetry(manifestUrl, cfg, user, pass, manifestPath, cfg.Manifest, false, null);
                var list = ParseManifest(ReadManifestText(manifestPath));
                Logger.Info("遠端清單 " + cfg.Manifest + " 共 " + list.Count + " 項");

                foreach (var e in list)
                {
                    if (string.Equals(e.File, SelfExeName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!cfg.SelfUpdate) continue;
                        string selfPath = SelfExePath;
                        string selfMd5 = File.Exists(selfPath) ? Deployer.Md5(selfPath) : "";
                        if (string.Equals(selfMd5, e.Md5, StringComparison.OrdinalIgnoreCase))
                            continue;

                        // 若先前已下載過 .new 且 MD5 已吻合，不重複下載，提示/觸發套用即可
                        string stagedNew = Path.Combine(Path.GetDirectoryName(selfPath) ?? cfg.ClientDir,
                                                        SelfExeName + ".new");
                        if (File.Exists(stagedNew) &&
                            string.Equals(Deployer.Md5(stagedNew), e.Md5, StringComparison.OrdinalIgnoreCase))
                        {
                            Logger.Info("啟動器自更新檔已就緒：" + stagedNew);
                            continue;
                        }
                        todo.Add(e);
                        continue;
                    }

                    string local = Path.Combine(cfg.ClientDir, e.File);
                    string localMd5 = File.Exists(local) ? Deployer.Md5(local) : "";
                    if (!string.Equals(localMd5, e.Md5, StringComparison.OrdinalIgnoreCase))
                        todo.Add(e);
                }
            }
            finally
            {
                TryDelete(manifestPath);
            }

            Logger.Info("需更新 " + todo.Count + " 個檔案" +
                        (todo.Count > 0 ? "：" + string.Join(", ", todo.ConvertAll(x => x.File).ToArray()) : ""));
            return todo;
        }

        /// <summary>
        /// 下載待更新檔到 .update 暫存區並逐個校驗 md5，最後寫出「路徑檔案」
        /// （.update/update.paths，每行 "partAbsolutePath|destRelativeName"）。
        /// 回傳路徑檔案路徑，供吞檔器（Patcher）套用。任一檔失敗即丟棄暫存檔並拋出。
        /// </summary>
        public static string DownloadUpdates(Config cfg, List<Entry> entries, Action<string, int> report)
        {
            if (entries == null || entries.Count == 0) return null;

            string user;
            string pass = ResolveCredentials(cfg, out user);
            string baseUrl = BuildBaseFtpUrl(cfg);
            string tmpDir = Path.Combine(cfg.ClientDir, TempDirName);
            Directory.CreateDirectory(tmpDir);

            var staged = new List<string>();
            try
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    int idx = i;
                    if (report != null)
                        report(string.Format("下載中 ({0}/{1}) {2}", idx + 1, entries.Count, Path.GetFileName(e.File)),
                               (idx * 100) / entries.Count);

                    string part = Path.Combine(tmpDir, BuildSafePartName(idx, e));
                    string url = AppendFtpPath(baseUrl, e.RemoteFile);

                    Action<long, long> onBytes = (done, total) =>
                    {
                        if (report == null) return;
                        if (total > 0)
                        {
                            int filePct = (int)Math.Min(100, (done * 100L) / total);
                            int overallPct = ((idx * 100) + filePct) / entries.Count;
                            report(string.Format("下載 ({0}/{1}) {2} {3}%",
                                   idx + 1, entries.Count, Path.GetFileName(e.File), filePct), overallPct);
                        }
                        else
                        {
                            report(string.Format("下載 ({0}/{1}) {2} ({3} KB)",
                                   idx + 1, entries.Count, Path.GetFileName(e.File), done / 1024),
                                   (idx * 100) / entries.Count);
                        }
                    };

                    FtpDownloadWithRetry(url, cfg, user, pass, part, e.File, true, onBytes);

                    string got = Deployer.Md5(part);
                    if (!string.Equals(got, e.Md5, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(part);
                        throw new InvalidDataException(
                            e.File + " 校驗失敗：期望 " + e.Md5 + "，實際 " + got + "（已丟棄，不落地）");
                    }

                    staged.Add(part);
                    Logger.Info("  已下載 " + e.File);
                }

                // 寫出路徑檔案：把更新放在路徑檔案中，吞檔器據此套用
                string pathsFile = Path.Combine(tmpDir, "update.paths");
                var sb = new StringBuilder();
                for (int i = 0; i < entries.Count; i++)
                    sb.AppendLine(staged[i] + "|" + entries[i].File);
                File.WriteAllText(pathsFile, sb.ToString(), new UTF8Encoding(false));

                if (report != null) report("下載完成，準備套用…", 100);
                return pathsFile;
            }
            catch (Exception)
            {
                foreach (var p in staged) TryDelete(p);
                throw;
            }
        }

        // ---- 清單解析 ------------------------------------------------------

        internal static List<Entry> ParseManifest(string text)
        {
            var ini = IniFile.Parse(text);
            int count = ini.GetInt("main", "count", -1);
            var list = new List<Entry>();

            if (count < 0)
            {
                for (int i = 0; ; i++)
                {
                    string f = ini.Get("update", "file_" + i, null);
                    if (string.IsNullOrEmpty(f)) break;
                    AddManifestEntry(list, f, ini.Get("update", "md5_" + i, ""));
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    string f = ini.Get("update", "file_" + i, null);
                    if (string.IsNullOrEmpty(f)) continue;
                    AddManifestEntry(list, f, ini.Get("update", "md5_" + i, ""));
                }
            }

            foreach (var e in list)
            {
                if (string.IsNullOrEmpty(e.Md5) || e.Md5.Length != 32 || !IsHex(e.Md5))
                    throw new InvalidDataException("清單項 md5 缺失或格式不對：" + e.File);
            }

            return list;
        }

        private static void AddManifestEntry(List<Entry> list, string rawPath, string md5)
        {
            string localRel = NormalizeRelativePath(rawPath);
            string remoteRel = NormalizeRemotePath(rawPath);
            list.Add(new Entry
            {
                File = localRel,
                RemoteFile = remoteRel,
                Md5 = (md5 ?? "").Trim()
            });
        }

        /// <summary>
        /// 正規化客戶端相對路徑（Mac 的 / 轉為 Windows \），並擋掉絕對路徑與 .. 跳脫。
        /// </summary>
        internal static string NormalizeRelativePath(string raw)
        {
            string p = (raw ?? "").Trim().Replace('/', '\\');
            while (p.StartsWith(".\\")) p = p.Substring(2);
            p = p.TrimStart('\\');

            if (p.Length == 0)
                throw new InvalidDataException("清單檔路徑不可為空");
            if (Path.IsPathRooted(p) || p.Contains(":"))
                throw new InvalidDataException("清單檔禁止絕對路徑或磁碟機代號：" + raw);

            string[] parts = p.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in parts)
            {
                if (seg == "." || seg == "..")
                    throw new InvalidDataException("清單檔包含非法相對段：" + raw);
            }
            return string.Join(Path.DirectorySeparatorChar.ToString(), parts);
        }

        internal static string NormalizeRemotePath(string raw)
        {
            string p = (raw ?? "").Trim().Replace('\\', '/');
            while (p.StartsWith("./")) p = p.Substring(2);
            p = p.TrimStart('/');
            if (p.Length == 0) throw new InvalidDataException("遠端路徑不可為空");
            string[] parts = p.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in parts)
            {
                if (seg == "." || seg == "..")
                    throw new InvalidDataException("遠端路徑包含非法段：" + raw);
            }
            return string.Join("/", parts);
        }

        private static string ReadManifestText(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            // 先驗 UTF-8（macOS 與新版工具產出皆為 UTF-8），失敗才退回系統預設編碼 (CP950)
            try
            {
                var utf8Strict = new UTF8Encoding(false, true);
                if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                    return utf8Strict.GetString(raw, 3, raw.Length - 3);
                return utf8Strict.GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.Default.GetString(raw);
            }
        }

        private static bool IsHex(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        private static string BuildSafePartName(int idx, Entry e)
        {
            string tag = (e.Md5 != null && e.Md5.Length >= 8) ? e.Md5.Substring(0, 8) : "00000000";
            string leaf = Path.GetFileName(e.File);
            var sb = new StringBuilder(leaf.Length);
            foreach (char c in leaf)
                sb.Append((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '.' || c == '_' || c == '-' ? c : '_');
            return string.Format("{0:D4}_{1}_{2}.part", idx, tag, sb);
        }

        // ---- FTP -----------------------------------------------------------

        private static string BuildBaseFtpUrl(Config cfg)
        {
            return "ftp://" + cfg.FtpHost + (cfg.FtpPort != 21 ? ":" + cfg.FtpPort : "") +
                   NormalizeDir(cfg.RemoteDir);
        }

        private static string AppendFtpPath(string baseUrl, string remoteRel)
        {
            string[] segs = remoteRel.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segs.Length; i++)
                segs[i] = Uri.EscapeDataString(segs[i]);
            return baseUrl + string.Join("/", segs);
        }

        private static void FtpDownloadWithRetry(string url, Config cfg, string user, string pass,
            string dest, string label, bool allowResume, Action<long, long> onBytes)
        {
            Exception last = null;
            bool forceRestart = !allowResume;

            for (int attempt = 0; attempt <= cfg.Retry; attempt++)
            {
                try
                {
                    long offset = (!forceRestart && File.Exists(dest)) ? new FileInfo(dest).Length : 0;
                    if (offset == 0 && File.Exists(dest)) TryDelete(dest);

                    long expectedTotal = -1;
                    if (offset > 0)
                    {
                        long remoteSize = TryGetFtpSize(url, cfg, user, pass);
                        if (remoteSize > 0 && offset > remoteSize)
                        {
                            TryDelete(dest);
                            offset = 0;
                        }
                        expectedTotal = remoteSize;
                    }

                    FtpDownload(url, cfg, user, pass, dest, offset, expectedTotal, onBytes);
                    return;
                }
                catch (WebException wex)
                {
                    last = wex;
                    // 若遠端不支援 REST 續傳，下一次改從 0 重抓
                    if (allowResume && File.Exists(dest))
                    {
                        var ftpResp = wex.Response as FtpWebResponse;
                        if (ftpResp != null &&
                            (ftpResp.StatusCode == FtpStatusCode.CommandNotImplemented ||
                             ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable))
                        {
                            forceRestart = true;
                        }
                    }
                    Logger.Warn(string.Format("下載 {0} 第 {1} 次失敗：{2}", label, attempt + 1, wex.Message));
                    if (attempt < cfg.Retry)
                        Thread.Sleep(1000 * (1 << Math.Min(attempt, 4)));
                }
                catch (Exception ex)
                {
                    last = ex;
                    Logger.Warn(string.Format("下載 {0} 第 {1} 次失敗：{2}", label, attempt + 1, ex.Message));
                    if (attempt < cfg.Retry)
                        Thread.Sleep(1000 * (1 << Math.Min(attempt, 4)));
                }
            }
            throw new IOException("下載失敗（已重試 " + cfg.Retry + " 次）：" + label, last);
        }

        private static long TryGetFtpSize(string url, Config cfg, string user, string pass)
        {
            try
            {
                var req = CreateFtpRequest(url, cfg, user, pass, WebRequestMethods.Ftp.GetFileSize);
                using (var resp = (FtpWebResponse)req.GetResponse())
                    return resp.ContentLength;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static void FtpDownload(string url, Config cfg, string user, string pass,
            string dest, long offset, long knownTotal, Action<long, long> onBytes)
        {
            var req = CreateFtpRequest(url, cfg, user, pass, WebRequestMethods.Ftp.DownloadFile);
            if (offset > 0) req.ContentOffset = offset;

            using (var resp = (FtpWebResponse)req.GetResponse())
            using (var rs = resp.GetResponseStream())
            using (var fs = new FileStream(dest, offset > 0 ? FileMode.Append : FileMode.Create,
                                           FileAccess.Write, FileShare.None))
            {
                if (rs == null) throw new IOException("FTP 回應串流為空：" + url);

                long total = knownTotal > 0 ? knownTotal
                           : (resp.ContentLength > 0 ? offset + resp.ContentLength : -1);
                long done = offset;
                long lastReportBytes = 0;

                var buf = new byte[64 * 1024];
                int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, n);
                    done += n;
                    if (onBytes != null && (done - lastReportBytes >= 256 * 1024 || done == total))
                    {
                        lastReportBytes = done;
                        onBytes(done, total);
                    }
                }
                if (onBytes != null) onBytes(done, total);
            }
        }

        private static FtpWebRequest CreateFtpRequest(string url, Config cfg, string user, string pass, string method)
        {
            var req = (FtpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Credentials = new NetworkCredential(user, pass);
            req.UseBinary = true;
            req.UsePassive = true;
            req.EnableSsl = cfg.FtpSsl;
            req.Timeout = cfg.Timeout * 1000;
            req.ReadWriteTimeout = cfg.Timeout * 1000;
            req.KeepAlive = false;
            return req;
        }

        // ---- 憑證（支援公開唯讀帳密 / 匿名 / 本機 DPAPI 加密）----------------

        private static string ResolveCredentials(Config cfg, out string user)
        {
            user = string.IsNullOrEmpty(cfg.FtpUser) ? "anonymous" : cfg.FtpUser;

            // 1) 本機 DPAPI 加密密碼
            if (!string.IsNullOrEmpty(cfg.FtpPassDpapi))
            {
                try
                {
                    byte[] raw = ProtectedData.Unprotect(
                        Convert.FromBase64String(cfg.FtpPassDpapi), null, DataProtectionScope.CurrentUser);
                    return Encoding.UTF8.GetString(raw);
                }
                catch (Exception ex)
                {
                    Logger.Warn("FTP DPAPI 密碼解不開（換機器或換使用者？）：" + ex.Message);
                }
            }

            // 2) EveLauncher.ini 設定的公開唯讀密碼（方便發給玩家免彈窗）
            if (!string.IsNullOrEmpty(cfg.FtpPass))
                return cfg.FtpPass;

            // 3) 匿名帳號免彈窗
            if (user.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ||
                user.Equals("ftp", StringComparison.OrdinalIgnoreCase))
            {
                return "anonymous@example.com";
            }

            // 4) 私人帳號且未設定密碼：彈窗詢問並用 DPAPI 加密回寫
            string typed = PasswordPrompt.Ask("FTP 密碼 — " + cfg.FtpHost + " / " + user);
            if (typed == null) throw new OperationCanceledException("使用者取消輸入 FTP 密碼");

            try
            {
                byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(typed), null,
                                                   DataProtectionScope.CurrentUser);
                AppendPassword(cfg, Convert.ToBase64String(enc));
            }
            catch (Exception ex)
            {
                Logger.Warn("FTP 密碼無法寫回設定（本次僅記憶體使用）：" + ex.Message);
            }
            return typed;
        }

        private static void AppendPassword(Config cfg, string b64)
        {
            string[] lines = File.ReadAllLines(cfg.ConfigPath, new UTF8Encoding(false));
            bool replaced = false;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimStart().StartsWith("ftp_pass_dpapi", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = "ftp_pass_dpapi=" + b64;
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
            {
                var list = new List<string>(lines);
                int at = list.FindIndex(x => x.Trim().StartsWith("[update]", StringComparison.OrdinalIgnoreCase));
                if (at < 0) list.Add("[update]");
                else at = at + 1;
                if (at < 0 || at > list.Count) at = list.Count;
                list.Insert(at, "ftp_pass_dpapi=" + b64);
                lines = list.ToArray();
            }
            File.WriteAllLines(cfg.ConfigPath, lines, new UTF8Encoding(false));
            Logger.Info("FTP 密碼已用 DPAPI 加密寫回設定");
        }

        // ---- 工具 ----------------------------------------------------------

        private static string NormalizeDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return "/";
            dir = dir.Replace('\\', '/');
            if (!dir.StartsWith("/")) dir = "/" + dir;
            if (!dir.EndsWith("/")) dir += "/";
            return dir;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
