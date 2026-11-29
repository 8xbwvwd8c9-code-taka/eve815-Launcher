# 815 登入器 FTP 自動更新與 Mac 開服器發布指南（方案 C）

本指南說明如何以 **macOS 開服器為主力、Windows 為輔助**，將客戶端補丁安全發布至 FTP，並讓玩家端的 `LinLauncher.exe` 開啟即自動比對 MD5、下載並原子套用更新。

---

## 一、玩家端 `EveLauncher.ini` 設定範例

將以下 `[update]` 區段填入玩家打包版的 `EveLauncher.ini`（並將 `master_dir = .`）：

```ini
[launcher]
profile      = eve815C
client_dir   = .
master_dir   = .
encoder_ini  = %MASTER%\Encoder.ini
launcher_exe = LinLauncher.exe
list_url     = http://127.0.0.1:7000/list.txt
port         = 7000
deploy_pak   = 1

[update]
enable         = 1
ftp_host       = patch.你的網域或IP
ftp_port       = 21
; 公開唯讀帳號（或設為 anonymous 且 ftp_pass 留空，玩家端均不彈密碼窗）
ftp_user       = evepatch
ftp_pass       = 公開唯讀密碼
ftp_pass_dpapi =
ftp_ssl        = 0
remote_dir     = /
manifest       = update.txt
timeout        = 15
retry          = 3
self_update    = 1
auto_check     = 1
auto_apply     = 1
```

> **注意**：
> - 請建立一個 **僅限唯讀下載** 的 FTP 帳號（如 `evepatch`）或匿名只讀根目錄，絕對不要把具有寫入權限的帳號密碼放進玩家端 `EveLauncher.ini`。
> - 若更新清單包含 `LinLogin.bin` 或 `LauncherDll.dll`，請務必同步更新 `[verify] known_good`（或視需求留空關閉前 8 碼檢查），否則 `Deployer` 會擋住啟動。

---

## 二、Mac 開服器架設輕量唯讀 FTP（Docker 範例）

在 macOS 上用 Docker 跑 `pure-ftpd` 或 `vsftpd` 最乾淨，不易受到系統權限與升級影響：

```bash
mkdir -p ~/eve815-ftp-root
docker run -d --name eve815-ftp \
  --restart unless-stopped \
  -p 21:21 -p 30000-30009:30000-30009 \
  -v ~/eve815-ftp-root:/home/ftpusers/evepatch \
  -e PUBLICHOST="你的對外IP或網域" \
  -e FTP_USER_NAME=evepatch \
  -e FTP_USER_PASS="唯讀密碼" \
  -e FTP_USER_HOME=/home/ftpusers/evepatch \
  stilliard/pure-ftpd
```

防火牆／路由器請開啟 **TCP `21`** 與被動模式埠段 **TCP `30000-30009`**。

---

## 三、Mac 端發布補丁流程（主力）

將需要同步給玩家的檔案放在一個乾淨目錄（例如 `~/eve815-patch-src/`，內含 `change.pak`、`Text/...`、`LinLauncher.exe` 等）：

1. **試跑檢查（不實際寫入）**：
   ```bash
   ./publish-ftp.sh --source ~/eve815-patch-src --local-ftp-root ~/eve815-ftp-root --check-encoding --dry-run
   ```
   腳本會自動：
   - 排除 `.DS_Store`、`._*`、`__MACOSX`、`*.log`、`*.bak`、`*.tmp`、`.update/`
   - 將檔案路徑正規化為 UTF-8 **NFC** 與 POSIX `/`（避免 Mac APFS NFD 中文檔名問題）
   - 檢查 `Encoder.ini`（應為 BIG5）與 `EveLauncher.ini`（應為 UTF-8 無 BOM）
   - 與現有 `update.txt` 比對 MD5，僅列出有異動的檔案

2. **正式本機發布（Mac FTP 與開服器同機時推薦）**：
   ```bash
   ./publish-ftp.sh --source ~/eve815-patch-src --local-ftp-root ~/eve815-ftp-root --check-encoding
   ```

3. **或上傳至遠端 FTP 主機**：
   ```bash
   EVE_FTP_PASS='你的上傳密碼' ./publish-ftp.sh \
     --source ~/eve815-patch-src \
     --host patch.example.com --port 21 \
     --user uploader --remote-dir /
   ```
   > 腳本固定 **先上傳所有異動實體檔，最後才上傳／原子改名 `update.txt`**，玩家不會抓到半套更新。

---

## 四、Windows 端輔助發布（編譯登入器或臨時發版用）

在 Windows PowerShell 執行（參數語意與 Mac 版完全一致）：

```powershell
# 試跑
.\Publish-Ftp.ps1 -SourceDir I:\815\patch_src -HostName patch.example.com -User uploader -DryRun

# 正式上傳（先設密碼於環境變數避免留在歷史記錄）
$env:EVE_FTP_PASS = '你的上傳密碼'
.\Publish-Ftp.ps1 -SourceDir I:\815\patch_src -HostName patch.example.com -User uploader -RemoteDir / -CheckEncoding
```
