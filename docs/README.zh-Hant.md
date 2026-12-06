# LanScreen

在 Android TV 上即時看到 Windows 電腦畫面、聽到電腦聲音的區域網絡串流工具。電腦端用顯示卡硬件編碼，電視端用硬件解碼，影音串流加密，設計供內網使用。

> **English summary** — LanScreen streams a Windows PC's screen and sound to an Android TV over your LAN. The PC captures with Desktop Duplication and encodes H.264 on the GPU (NVENC / Quick Sync / AMF); the TV app decodes with MediaCodec in low-latency mode. Each fresh installation generates its own 256-bit key (rebuilds reuse the existing key), and the stream is mutually authenticated and encrypted (AES-256-CTR + HMAC-SHA256). One `BUILD.bat` produces both the PC server and the TV APK — no Visual Studio, Android Studio or Gradle needed.

## 特點

- **低延遲**：DXGI Desktop Duplication 擷取，顯示卡硬件 H.264 編碼；電視端 MediaCodec 低延遲模式，畫面積壓時只顯示最新一張
- **電腦聲音**：WASAPI loopback 擷取系統混音；串流期間可自動將電腦喇叭靜音，結束後還原
- **只限內網、全程加密**：首次編譯產生獨立金鑰，重新編譯時沿用原有金鑰，雙向驗證，AES-256 加密並以 HMAC-SHA256 防竄改
- **一鍵編譯**：`BUILD.bat` 自動下載免安裝工具，同時產生電腦端 EXE 和電視端 APK
- **只看不控**：電視端不會傳送任何控制指令，電腦端亦不接受任何控制

## 系統需求

| 項目 | 需求 |
|---|---|
| 電腦 | Windows 10 / 11（64 位元）；建議有 NVIDIA、Intel 或 AMD 顯示卡 |
| 電視 | Android TV / Google TV，Android 5.0 或以上 |
| 網絡 | 電腦和電視在同一個內網；電視建議用有線網絡或 5GHz Wi-Fi |
| 編譯 | 第一次需要上網，自動下載約 430 MB 工具 |

## 快速開始

1. 下載本專案（`Code → Download ZIP` 或 `git clone`），放在純英文路徑，例如 `C:\LanScreen`
2. 雙擊 **`BUILD.bat`**，完成後會得到 `LanScreenServer.exe` 和 `LanScreen-TV.apk`
3. （建議）在受信任的家庭網絡執行 **`setup_firewall.bat`**，只容許同一子網、私人網絡的裝置連入。不要把公共 Wi-Fi 改成私人網絡；如腳本詢問是否將所有 Public 網絡改為 Private，請選 N，並在 Windows 設定手動調整目前受信任的網絡。
4. 把 `LanScreen-TV.apk` 安裝到電視（USB 手指加檔案管理器、Send Files to TV，或 `adb install`）
5. 在電腦執行 `LanScreenServer.exe`，再在電視開啟「**電腦畫面**」，會自動找到電腦

> **注意**：每個人都必須自行編譯。APK 和 EXE 綁定編譯時產生的專屬金鑰，請**不要**公開或分享編譯好的 APK、`secret.key` 或 `signing.keystore`，亦不要放到 GitHub Releases。`.gitignore` 已排除這些檔案。

## 運作原理

```mermaid
flowchart LR
    subgraph PC["Windows 電腦：LanScreenServer"]
        A["Desktop Duplication<br/>FFmpeg ddagrab"] --> B["顯示卡 H.264 編碼<br/>NVENC / QSV / AMF / MF / x264"]
        B -->|"FLV（stdout）"| C["FLV 解析<br/>轉為 Annex-B"]
        D["WASAPI loopback<br/>系統混音"] --> E["16-bit 立體聲 PCM"]
        C --> F["AES-256-CTR 加密<br/>HMAC-SHA256 驗證"]
        E --> F
    end
    F -->|"TCP 45678（只限內網）"| G
    subgraph TV["Android TV：電腦畫面 App"]
        G["驗證並解密"] --> H["MediaCodec 硬件解碼<br/>低延遲模式"]
        H --> I["SurfaceView 顯示"]
        G --> J["AudioTrack<br/>低延遲播放"]
    end
```

### 電腦端（`src/pc`，C#）

- FFmpeg 的 `ddagrab` 透過 DXGI Desktop Duplication 擷取畫面（不支援時改用 GDI），縮放並轉為 BT.709 NV12
- 啟動時自動測試編碼器，依序選用 `h264_nvenc` → `h264_qsv` → `h264_amf` → `h264_mf` → `libx264`；設定為無 B-frame、CBR、短 VBV 緩衝、每 10 秒一個關鍵影格
- FFmpeg 以 FLV 格式輸出到 stdout。FLV 每個畫面都附長度，伺服器可在畫面編碼完成的一刻轉發，毋須等待下一個畫面；同時把 AVC 格式轉為 Annex-B，並在每個關鍵影格前補上 SPS/PPS
- WASAPI loopback（COM interop）擷取系統混音，轉為 16-bit 立體聲（5.1 / 7.1 自動混音），預設播放裝置改變時自動切換
- `IAudioEndpointVolume` 在串流期間把電腦喇叭靜音，斷線或關閉視窗時還原
- Windows Job Object 確保伺服器關閉時 FFmpeg 一併結束；停用主控台 QuickEdit，避免點擊視窗令串流停頓

### 電視端（`src/tv`，Java）

- 不使用 AndroidX 和 Gradle，只依賴 Android SDK（API 21–34），APK 約 30 KB
- `MediaCodec` 硬件 H.264 解碼直接輸出到 `SurfaceView`；設定 `KEY_LOW_LATENCY`，並按晶片加入 Qualcomm、Amlogic、MediaTek、Exynos、HiSilicon 的低延遲參數，失敗時自動退回標準設定
- 同時有多張解碼完成的畫面時只顯示最新一張；解析 SPS 取得實際解像度，保持畫面比例
- `AudioTrack` 低延遲模式播放；積壓超過 60 ms 自動跳過，避免電腦與電視的時脈差異令延遲越積越多
- 解碼出錯時要求電腦重新送出關鍵影格，自動恢復

### 網絡協定與安全

| 項目 | 設計 |
|---|---|
| 搜尋 | UDP 45679 廣播。請求和回應都附 HMAC，沒有金鑰的裝置收不到任何回應 |
| 串流 | TCP 45678，停用 Nagle（`TCP_NODELAY`） |
| 驗證 | 雙向 challenge-response：雙方各出 16 bytes 隨機數，以 HMAC-SHA256 證明持有金鑰 |
| 連線金鑰 | 每次連線以 HMAC 從主金鑰和雙方隨機數推導獨立的加密金鑰及驗證金鑰 |
| 加密 | AES-256-CTR，IV = 封包序號（8 bytes）‖ 區塊計數器（8 bytes） |
| 完整性 | HMAC-SHA256（取前 128 bits），涵蓋序號、長度和密文，可偵測竄改、重播和亂序 |
| 存取控制 | 只接受私有 IP（10/8、172.16/12、192.168/16、169.254/16、127/8）；不使用 UPnP；防火牆規則只限 LocalSubnet 和私人網絡 |
| 攻擊面 | 握手後電視只會送出 1 byte 心跳（0）或「請重送關鍵影格」（1），電腦端不解析其他任何指令 |

```mermaid
sequenceDiagram
    participant TV as Android TV
    participant PC as LanScreenServer
    TV->>PC: UDP 廣播：LSCQ ‖ nonce ‖ HMAC
    PC-->>TV: LSCR ‖ TCP 埠 ‖ HMAC（只回應持有金鑰的裝置）
    TV->>PC: TCP：LSC1 ‖ Nc
    PC-->>TV: LSC1 ‖ Ns
    TV->>PC: HMAC(K, client-auth ‖ Nc ‖ Ns)
    PC-->>TV: HMAC(K, server-auth ‖ Nc ‖ Ns)
    Note over TV,PC: 雙方推導本次連線的加密及驗證金鑰
    PC-->>TV: 加密的影像和聲音封包
    TV->>PC: 每秒 1 byte 心跳
```

封包格式：

```
[長度 4 bytes][AES-256-CTR 密文][HMAC 標籤 16 bytes]
解密後：[類型 1 byte][內容]
類型：1 影像設定（SPS/PPS）  2 影像畫面（Annex-B）  3 聲音設定  4 聲音 PCM  5 資訊文字  6 心跳
```

### 編譯系統（`BUILD.bat` + `src/BuildTool.cs`）

`BUILD.bat` 先用 Windows 內建的 C# 編譯器（.NET Framework 4.x 的 `csc.exe`，支援至 C# 5）編譯 `BuildTool.cs`，再由它完成其餘步驟：

1. 產生 256-bit 隨機金鑰（`secret.key`）
2. 用同一個內建編譯器編譯 `LanScreenServer.exe`
3. 下載 FFmpeg、OpenJDK 17、Android build-tools 34 及 `android.jar`；Android 套件會核對 SHA-1，FFmpeg / JDK 主要來源在可取得校驗值時核對 SHA-256，備用下載來源未核對雜湊，全部放在 `tools` 資料夾，免安裝
4. 用 `System.Drawing` 繪製電視桌面橫幅和圖示，並把金鑰寫入 `Secret.java`
5. `javac` → `d8` → `aapt2 compile / link` → `jar` 加入 `classes.dex` → `zipalign` → `apksigner`（v1 / v2 / v3 簽署）

整個流程不需要 Visual Studio、Android Studio 或 Gradle；之後重新編譯會沿用 `tools`，可以離線完成。

## 設定（`config.ini`）

| 設定 | 預設 | 說明 |
|---|---|---|
| `fps` | 60 | 每秒畫面數 |
| `bitrate_mbps` | 20 | 位元率。有線網絡 30–50；5GHz Wi-Fi 15–25；2.4GHz Wi-Fi 8–12 |
| `max_height` | 1080 | 最高解像度（高度）。4K 電腦配 4K 電視可試 2160，並提高位元率 |
| `monitor` | 0 | 多螢幕時擷取第幾個（0 = 第一個） |
| `encoder` | auto | 或指定 `h264_nvenc`、`h264_qsv`、`h264_amf`、`h264_mf`、`libx264` |
| `audio` | 1 | 傳送電腦聲音 |
| `mute_pc` | 1 | 串流期間把電腦喇叭靜音，結束後還原 |
| `port` | 45678 | TCP 連接埠 |

修改後重新開啟 `LanScreenServer.exe` 即生效，不用重新編譯。

## 電視遙控器

| 按鍵 | 功能 |
|---|---|
| OK | 顯示／隱藏即時資訊（解像度、fps、Mbps）；未連線時手動輸入電腦 IP |
| 選單 | 手動輸入電腦 IP |
| 返回 | 離開 |

## 專案結構

```
LanScreen/
├── BUILD.bat                 一鍵編譯
├── setup_firewall.bat        防火牆設定（只限內網、私人網絡）
├── config.ini                電腦端設定
└── src/
    ├── BuildTool.cs          下載工具、產生金鑰、編譯 EXE 和 APK
    ├── pc/                   電腦端（C#）
    │   ├── Program.cs        主程式、設定、連線管理、資源清理
    │   ├── Net.cs            搜尋、握手、加密串流
    │   ├── Video.cs          編碼器偵測、FFmpeg、FLV 解析
    │   └── Audio.cs          WASAPI 擷取、自動靜音
    └── tv/                   電視端（Java）
        ├── AndroidManifest.xml
        └── java/com/lanscreen/tv/
            ├── MainActivity.java   介面、連線流程、遙控器
            ├── LanClient.java      搜尋、握手、解密
            ├── VideoDecoder.java   低延遲硬件解碼
            ├── AudioPlayer.java    低延遲聲音播放
            ├── SpsParser.java      解析畫面尺寸
            └── Crypto.java         HMAC 等加密工具
```

編譯後產生的 `tools/`、`build/`、`secret.key`、`signing.keystore`、`LanScreenServer.exe`、`LanScreen-TV.apk` 已在 `.gitignore` 排除。

## 疑難排解

| 問題 | 解決方法 |
|---|---|
| 電視一直「尋找電腦」 | 確認電腦端視窗已開啟、兩部機在同一個網絡（路由器的「訪客網絡」或「AP 隔離」會令裝置互相看不到）；檢查私人網絡設定及執行 `setup_firewall.bat`；或在電視按 OK 輸入電腦視窗顯示的內網 IP |
| 電視顯示「金鑰不符」 | 電視上的 APK 與電腦端不是同一組配對金鑰，請重新安裝最新的 `LanScreen-TV.apk` |
| 電腦靜音後電視也沒有聲音 | 少數音效驅動會連擷取一起靜音。把 `mute_pc` 改為 0；想電腦不出聲，可插上一副耳機（不用戴） |
| 畫面不順或有延遲 | 電視改用有線網絡或 5GHz Wi-Fi；按 OK 看即時 fps / Mbps；調低 `bitrate_mbps` 或 `fps`。電腦視窗顯示 `libx264 (CPU)` 代表未用到顯示卡，更新顯示卡驅動通常可解決 |
| 編譯失敗 | 把資料夾搬到 `C:\LanScreen`；檢查網絡、代理伺服器或防毒軟件有否攔截下載 |
| 懷疑金鑰外洩 | 刪除 `secret.key` → 重新執行 `BUILD.bat` → 在電視重新安裝 APK，舊 APK 即時失效 |

## 原始開發紀錄（本次整理未重新驗證）

- 以相同版本的 Android build-tools 34 及 JDK 17 完整重現 APK 編譯流程：APK 通過 v1 / v2 / v3 簽署驗證，`resources.arsc` 保持不壓縮（Android 11 以上的要求），manifest 包含 Android TV 桌面入口及橫幅
- 電腦端及 BuildTool 以 C# 5 語法規則編譯通過（Windows 內建 `csc.exe` 的上限）
- 端到端測試：實際的電腦端伺服器（以測試圖案及測試音代替桌面）配合電視端的網絡程式碼，驗證了搜尋、雙向驗證、加密影音傳輸及關鍵影格重送；收到的 H.264 串流全部畫面解碼零錯誤；金鑰不符的裝置無法搜尋到電腦，連線亦被拒絕

Windows 的畫面擷取、顯示卡編碼、聲音擷取以及電視上的實際播放效果會因硬件及驅動程式而異，歡迎在 Issues 回報。

## 已知限制

- 電腦端只支援 Windows；影像只使用 H.264（相容性最好）
- 同一時間只有一部電視可以觀看，新的連線會取代舊的連線
- 有版權保護的影片（例如 Netflix）會顯示黑色；UAC 視窗及鎖定畫面無法擷取（Windows 安全桌面）

## 第三方元件

本專案不包含任何第三方二進位檔。以下元件在編譯時由 `BUILD.bat` 從官方來源下載，各自按其授權條款使用：

| 元件 | 用途 | 來源／授權 |
|---|---|---|
| FFmpeg | 畫面擷取及編碼 | gyan.dev／BtbN builds，GPL |
| Microsoft Build of OpenJDK 17 | 編譯 Java | GPLv2 with Classpath Exception |
| Android SDK Build-Tools 34、Platform 34 | 編譯 APK | Android Software Development Kit License Agreement |

## 授權

MIT License，詳見 [LICENSE](../LICENSE)。
