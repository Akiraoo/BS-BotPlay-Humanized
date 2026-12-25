# BS-BotPlay-Humanized

[English](README_EN.md) | [中文](README.md)

[![Game Version](https://img.shields.io/badge/Beat%20Saber-1.40.8-blue.svg)](https://beatsaber.com/)
[![BSIPA](https://img.shields.io/badge/BSIPA-^4.3.0-orange.svg)](https://github.com/bsmg/BeatSaber-IPA-Reloaded)
[![BeatLeader](https://img.shields.io/badge/BeatLeader-^0.10.666-red.svg)](https://beatleader.com/)
[![BSML](https://img.shields.io/badge/BSML-^1.12.0-purple.svg)](https://github.com/monkeymanboy/BeatSaberMarkupLanguage)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

> **非官方分支**：原作是 haha6ha 的 [AutoPlay](https://github.com/haha6ha/AutoPlay)。本分支適配 BeatLeader **0.10.666**，並把揮刀動作改成「從真人回放訓練出來的模型」驅動。

為 **Beat Saber** 任意選中的譜面一鍵生成擬真 `.bsor` 回放，並直接在遊戲內用 BeatLeader 回放器播放。

## ✨ 和原版的差異

- **適配 BeatLeader 0.10.666**（含譜面成績上傳修正的版本）
- **真人動作模型**：揮刀軌跡、手腕扭轉、反手、8 字形回揮、停頓時的手部小幅晃動，全部從真人 BeatLeader 回放統計而來
  - 依照 NJS / JD / RT 決定預備動作的時機，不是到最後一刻才猛砍
  - 依「前後兩刀的轉向角度」分組的揮刀模板，tech 譜也能走出合理的路徑
  - 來回揮時折返繞一個弧（往哪邊繞照真人的習慣），不會原路折返（訓練器 v8 起）；切中前後每一刀都走穩定的線，不加手部抖動
  - 切中前後速度連續，間隔夠長時揮得慢一點，不會揮完急停
  - 無方向方塊用動態規劃挑最順的方向，不打亂節奏
  - 手腕指向限位（模擬人體關節的活動範圍）、扭轉彈簧、手臂延遲，避免瞬移和翻轉
  - 躲牆時光劍會跟著身體移動，頭部傾斜角度收斂，觀看不暈
  - 躲牆（蹲下、左右閃）、躲炸彈、點塊斜切都照真人的習慣；劍不會穿過頭或戳到眼睛
- **個人習慣存進模型**：點塊斜切角度、上下排揮向、閃牆 / 蹲牆曲線、躲炸彈的距離，訓練時從你的回放（和對應譜面）量出來
- **分數照動作算**：照遊戲的碰撞判定和計分規則模擬每一刀（和 BeatLeader 伺服器重算的結果一致），前揮、後揮不夠的刀會自動揮大一點，切面會修到方塊中心；切的時候方塊離你多遠（提早多少切）是從你的回放學的（訓練器 v5 起）
- **模型是獨立檔案**（`.apmodel`），可以換、可以自己訓練、可以分享
- **遊戲內訓練**：選日期範圍，用你自己的本機回放訓練出你的動作風格（會驗證玩家 ID，只用你本人的回放）；可以開啟持續追蹤，在背景自動重訓
- **模型資訊**：訓練版本、日期範圍、篩選條件、BeatLeader / ScoreSaber 星數分佈等，不含任何玩家 ID
- **簽章**：作者發布的模型有 RSA 簽名，遊戲內會顯示「官方 ✓」；被改過的模型會被標示出來
- **浮水印**：生成的 `.bsor` 會在 `customData["BotPlay"]` 記錄產生器版本、模型名稱與指紋

## 🤖 實際應用

生成器已經實際用在一個 BeatLeader 機器人帳號上：回放都由本模組和作者的模型生成，再用 `tools/BotUpload` 上傳。可以到這裡看它的成績和回放：

**https://beatleader.com/u/363624**

## ⚖️ 免責聲明

- 本模組僅用於**譜面演示、回放觀賞、演算法學習與研究**。
- 生成的 `.bsor` 回放，玩家都會被標記為 "Bot Play"，並帶有上述浮水印。
- 請勿用於任何破壞排行榜或多人對戰公平性的行為，尊重 BeatLeader 與 Beat Saber 社群規範。

## 🚀 安裝

1. 先裝好前置模組：**BSIPA**、**BeatLeader 0.10.666+**、**BeatSaberMarkupLanguage (BSML)**
2. 把 `BotPlay.dll` 放進 `Beat Saber/Plugins/`（從 [Releases](../../releases) 下載，或自己從原始碼建置）。舊版的 `auto_replay.dll` 要刪掉
3. 放一個模型到 `Beat Saber/UserData/BotPlay/Models/`：
   - 直接用作者的範例模型：[`sample-model/Akiraoo-v7.apmodel`](sample-model/Akiraoo-v7.apmodel)（舊版在 [`sample-model/older/`](sample-model/older/)，見[作者模型版本](#作者模型版本)）
   - 或是進遊戲後用自己的回放訓練（見下方）
4. 啟動遊戲

> 沒有任何模型時，按 PEPE 按鈕不會生成，會提示你先放模型或訓練。

## 🎮 使用

1. 進入 Solo，選好曲子與難度（可以加修飾符、左手模式）
2. 按歌單和排行榜中間的 **PEPE 蛙按鈕**，生成 `.bsor` 回放
3. 模組會自動用 BeatLeader 回放器播放

### 模型設定（設定 → 模組設定 → BotPlay）

**「模型」頁**
- 切換 `Models/` 裡的模型，顯示簽章狀態、指紋和**模型資訊**：
  - 訓練器與 BotPlay 版本、玩家名稱、裝置、遊戲 / BeatLeader 版本
  - 日期範圍與篩選條件、每一步篩完剩幾份、採用的回放期間、譜面數、揮刀數
  - NPS、BeatLeader 星數分佈（unranked 也有 AI 估計）與 tech / pass / acc 分項、ScoreSaber ranked 份數與星數
  - **不存任何玩家 ID**。未簽名的模型資訊僅供參考
- 打包成 `.apmodel`（混淆、不簽名）、重新整理

**「訓練」頁**
| 項目 | 說明 |
|---|---|
| 從 / 到 | 日期範圍（拉到最右邊 = 不限日期） |
| 同一張譜最多 | 同譜同難度只取最新幾份，避免刷同一張譜讓模型只學到那幾張（預設 3） |
| 總數上限 | 超過時在日期範圍內**平均抽樣**（預設 300）。不影響模型大小，只影響訓練時間 |
| 最低 BL 星數 | 依 BeatLeader 星數篩選（查不到星數的譜不受影響） |
| 查詢 BL / SS 星數 | 用公開 API 查詢（不需要帳號），快取在 `UserData/BotPlay/star-cache.json`；只在訓練時連網 |
| 只用 ranked 譜 | 只用 BeatLeader 或 ScoreSaber 上 ranked 的譜 |
| acc 優先 | 同一張譜取分數最高的；超過總數上限時取 acc 最高的（acc = 分數 / BL 記錄的滿分） |

- 調整時會即時預覽：`範圍內 → 本人 → 符合條件 → 去重複 → 星數篩選 → 採用`
- **只使用本人的回放**：先向平台取得目前登入的玩家 ID，每份回放都要相符
- 自動排除：非 Standard、左手模式、FS / SF / SS、平均 NPS < 1.5，以及**身高設定**和中位數差超過 10 cm 的回放
- 輸出為未打包、可讀的 `Models/my-日期/model.json` 與訓練報告

**「自動訓練」頁**
- 開啟「持續追蹤最新回放」後，每多 N 份新回放（預設 10）就在**選單閒置時**於背景重新訓練 `Models/my-auto/`
- 滾動範圍使用「訓練」頁的「從」（例如最近 30 天），其他條件相同；開始打歌會暫停
- 只有正在使用 `my-auto` 時才會自動切換到新版本，舊版保留在 `my-auto.bak/`

**身高**：模型會記錄訓練回放的**遊戲內身高設定**（中位數）和**實際頭高**。身高設定決定方塊和牆的上下位置（實測每高 1 m 上移約 0.5 m），所以生成時回放身高就用這個設定值，方塊位置才會和錄製時一樣；頭的位置則用實際頭高。舊模型沒有身高資料，維持 1.50 m。

> 資料不是越多越好：實測 80 份 → 300 份 → 900 份，和真人的偏差反而越來越大（打法會隨時間改變），建議用最近一段時間的回放。

## 📦 模型格式

- **未打包**：`Models/<名稱>/model.json`，純文字參數（手部位置模型、扭轉模型、指向限位、揮刀模板、反手扭轉偏移）
- **打包**：`Models/*.apmodel`，`APMD` 標頭 + 混淆後的 gzip 內容 + 可選的 RSA-2048 / SHA-256 簽章
  - 混淆只是讓參數不能一眼讀出，**不是加密**
  - 遊戲內只有公鑰（`Core/OfficialKey.cs`），用來驗證作者簽名

### 作者模型版本

都有作者簽名（Official ✓）。檔名就是遊戲裡顯示的名稱；檔案裡記錄的原始名稱和指紋不變，舊回放的浮水印仍然對得上。

| 檔案 | 原始名稱 | 建立 | 訓練器 | 回放 | 備註 |
|---|---|---|---|---|---|
| `Akiraoo-v7` | Akiraoo-v7 | 2026-12-25 | BotPlay-trainer v8 | 52 份 | Quest 3，重新學過揮刀曲線、折返弧線和收勢，其他沿用 v6，不含手部抖動；1.6.0 起的範例模型，bot 帳號用的就是這個。1.5.0 也能載入，但折返弧線要 1.6.0 起才會用到 |
| `older/Akiraoo-v6` | Akiraoo-1207-acc94 | 2026-12-13 | BotPlay-trainer v5 | 48 份 | Quest 3，含頭部晃動、箭頭轉向、手部抖動；1.5.0 |
| `older/Akiraoo-v5` | Akiraoo-ranked30-acc-v5 | 2026-11-20 | BotPlay-trainer v5 | 120 份 ranked | Quest 2；1.4.0 |
| `older/Akiraoo-v4` | Akiraoo-ranked30-acc-v4 | 2026-11-18 | BotPlay-trainer v4 | 107 份 ranked | Quest 2；1.3.0 |
| `older/Akiraoo-v3` | Akiraoo-ranked30-acc-v3 | 2026-11-17 | AutoPlay-trainer/1 | 107 份 ranked | Quest 2；1.2.0，沒有個人習慣資料 |
| `older/Akiraoo-v2` | Akiraoo-v2 | 2026-11-17 | python-tools | 109 份 | 1.1.0，舊格式，沒有詳細訓練資訊 |

> 舊模型缺少的資料（切點偏移、點塊方向、閃牆等）會用內建預設，切得反而更「準」、更像機器，分數比較高不代表比較像人。

## 👨‍💻 從原始碼建置

```bash
git clone https://github.com/Akiraoo/BS-BotPlay-Humanized.git
cd BS-BotPlay-Humanized
dotnet build BotPlay.csproj -c Release -p:BeatSaberDir="你的BeatSaber路徑"
```

- 預設會把 dll 複製到遊戲的 `Plugins/`；加 `-p:CopyToGame=false` 可以關掉
- 命令列模型工具：`tools/ApModelTool`（train / pack / sign / unpack / inspect / keygen），和遊戲內共用 `Core/` 的訓練器
- 分析與離線模擬用的 Python 腳本：見 [`tools/README.md`](tools/README.md)

### 📝 結構

```
├── Core/                     # 不依賴 Unity：模型格式、.apmodel 打包/簽章、bsor 讀取、訓練器
├── UI/                       # BSML 設定頁
├── BotPlayGenerator.cs    # 回放生成核心（含浮水印）
├── BotPlayManager.cs      # 取得選定譜面並驅動生成與播放
├── NoteSwingPlanner.cs       # 揮刀規劃：模板、無方向方塊 DP、躲炸彈
├── PoseCalculator.cs         # 頭部躲牆、手部軌跡（扭轉彈簧、反手、手臂延遲、停頓晃動）
├── GameRules.cs              # 遊戲的碰撞判定與計分（模擬每一刀）、躲炸彈檢查
├── CutRefiner.cs             # 照模擬結果修整：切面對準中心、前後揮補滿
├── HumanModel.cs             # 手部位置 / 扭轉 / 限位模型
├── SwingTemplates.cs         # 揮刀模板查詢
├── RollOffsets.cs            # 反手扭轉偏移
├── ModelManager.cs           # 模型載入、選擇、儲存、打包
├── sample-model/             # 作者的範例模型（已簽名）
└── tools/                    # ApModelTool 與 Python 分析工具
```

## 🙏 致謝

- 原作：[haha6ha/AutoPlay](https://github.com/haha6ha/AutoPlay)
- 範例模型只使用作者 Akiraoo 本人的 BeatLeader 回放訓練

## 📄 授權

[MIT License](LICENSE)
