# PlayRemote（C# 版）

C# / .NET 10 port of the Windows part of [playremote](https://github.com/stark640423/playremote) (MIT):
the PlayRemote BLE voice remote driver with per-key single / double / long-press actions and hold-to-talk voice.
Everything below is in Traditional Chinese.

> **Unofficial.** This is an independent C# port. It is not affiliated with or endorsed by the upstream
> playremote project or its author, or by the maker of the PlayRemote remote.
>
> **非官方。** 這是獨立的 C# 移植版，與上游 playremote 專案及其作者、PlayRemote 遙控器的製造商都沒有關係，也未經他們認可。

---

把原本 Python 版（`gui.py` + `playremote.py` 與其 Windows 層）改寫成 C#，功能與設定檔格式相同，`config.toml` 可以直接沿用。

**上游基準**：移植自上游 commit [`0aef58f`](https://github.com/stark640423/playremote/commit/0aef58fcfd44dec32887063ff77c916687c2182a)（2026-12-07，在 `v0.3.8` 之後）。C# 版的版號獨立，不對應上游版號；之後跟上游同步時更新這一行。

## 對照

| Python | C# | 說明 |
|---|---|---|
| `gui.py`（PySide6） | `UI/MainForm.cs`、`UI/Cards.cs`、`UI/RemoteView.cs`、`UI/ActionDialog.cs`（WinForms） | 設定視窗、系統匣、開機自啟 |
| `playremote.py`、`gestures.py` | `Core/Driver.cs`、`Core/GestureDetector.cs` | 驅動本體、單擊 / 雙擊 / 長按判定 |
| `config_store.py`（tomllib） | `Core/Config.cs`（Tomlyn） | 讀寫 `config.toml`，輸出格式與 Python 版一致 |
| `rawinput.py` | `Win32/RawInputListener.cs`、`Win32/KeyBlocker.cs` | Raw Input、低階鍵盤 hook（先擋後補） |
| `winio.py` | `Win32/WinIO.cs` | 送組合鍵、Unicode 打字、啟動程式 |
| asyncio 迴圈 + `pump()` | `Win32/LoopThread.cs` | 輸入執行緒：訊息迴圈、`Post()` / `Delay()` |
| `audio.py`（`AtvvMic`） | `Ble/AtvvMic.cs` | ATVV 1.0 協定、IMA ADPCM 解碼 |
| `probe.py` + bleak | `Ble/BleRemote.cs`（WinRT） | 找已配對裝置、連線、GATT 通知 |
| `virtualmic.py`（sounddevice + pycaw） | `Audio/VirtualMic.cs`（NAudio + IPolicyConfig） | VB-CABLE 虛擬麥克風、切換預設麥克風 |

macOS 版與探測 / 韌體工具（`probe.py`、`atvv_probe.py`、`hidwatch.py`、`fw*.py` 等）沒有移植。

## 建置與執行

需要 .NET 10 SDK（或更新版本）。

```powershell
dotnet build -c Release
.\bin\Release\net10.0-windows10.0.19041.0\PlayRemote.exe
```

參數：

- `--tray`：啟動時只顯示系統匣圖示。
- `--cli [-v] [--config 路徑]`：命令列驅動（會開一個主控台視窗，Ctrl+C 結束；`-v` 印出所有原始事件）。

打包成單一資料夾（目標電腦不用裝 .NET）：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o publish
```

`config.toml`、`playremote.log`、`captures/` 都放在 exe 旁邊；第一次執行沒有 `config.toml` 時會從 `config.example.toml` 複製一份。

## 和 Python 版的差異

- 同時只允許執行一份（避免兩個鍵盤 hook 讓動作觸發兩次）。Python 版與 C# 版不要同時開。
- `--cli` 會開新的主控台視窗，而不是印在原本的終端機。
- 執行 `run` 動作與辨識指令時用 `cmd.exe /s /c`，不會跳出黑色主控台視窗。
- 已知限制與 Python 版相同：數字鍵、方向鍵、退格的第一下會漏進目前視窗（Windows 使用者層 API 的極限）。

## 沒有程式碼簽章

[Releases](https://github.com/blackgat/PlayRemote.CSharp/releases) 裡的 `PlayRemote.exe` 沒有數位簽章，所以：

- **SmartScreen**：第一次執行時，Windows 可能跳出「Windows 已保護您的電腦」。確認檔案來源後，按「其他資訊」→「仍要執行」。
- **防毒軟體誤判**：程式會安裝全域鍵盤 hook、模擬按鍵、執行設定檔裡的指令，這些行為跟鍵盤側錄或惡意程式的特徵相似，部分防毒軟體可能會警告或隔離。需要的話把 exe 加入排除清單。
- **自己核對檔案**：每個 Release 都附 `SHA256SUMS`，下載後可以比對：
  ```powershell
  Get-FileHash .\PlayRemote-0.1.0-win-x64.zip -Algorithm SHA256
  ```
- **不放心就自己編譯**：照上面「建置與執行」從原始碼建置，行為完全相同。

## 授權

MIT，見 [LICENSE](LICENSE)。
