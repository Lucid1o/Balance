<div align="center">

# 🎧 Balance

**Smart audio ducking for Windows. Hear what matters.**

![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D4)
![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)
![UI](https://img.shields.io/badge/UI-WPF-2C2C2C)
![AI](https://img.shields.io/badge/on--device%20AI-YAMNet%20%2B%20ONNX-FF6F00)
![Status](https://img.shields.io/badge/status-v0.1%20beta-yellow)

</div>

<p align="center">
  <img src="docs/Screenshot%202026-12-27%20031441.png" alt="Balance screenshot 1" width="30%">
  <img src="docs/Screenshot%202026-12-27%20031450.png" alt="Balance screenshot 2" width="30%">
  <img src="docs/Screenshot%202026-12-27%20031457.png" alt="Balance screenshot 3" width="30%">
</p>

Balance watches the audio sources on your PC, picks the one that matters most and lowers the rest. An optional Chrome/Edge extension lets it control browser tabs separately.

> **Beta:** several features have not been fully tested in real-world use. See [Project status](#-project-status).

## ✨ Features

- **Per-source ducking:** one main source, the others lowered
- **On-device sound detection:** YAMNet recognises speech, music and effects
- **Smart priority:** considers calls, speech and the window you are using
- **Stable switching:** a 2-second delay prevents rapid flipping; calls take over immediately
- **Browser tab control:** separate levels for tabs and windows
- **Manual control:** drag to choose the main source, or return to Auto
- **Quick actions:** Pause button and `Ctrl+Alt+B` to swap the main source

## 🧠 How it works

```text
Windows app audio ───────────────┐
                                 ├──► Balance engine
Browser extension (127.0.0.1) ───┘          │
                                            ▼
                                  YAMNet sound detection
                                            │
                                            ▼
                                    Priority decision
                                            │
                                            ▼
                                  Smooth volume changes
```

## 🚀 Quick start

**Requirements:** Windows x64, .NET 8 SDK, and Chrome or Edge for tab control.

From the repository root:

```powershell
dotnet restore .\Balance.sln
dotnet build .\Balance.sln -c Release --no-restore
dotnet test .\Balance.sln -c Release --no-build
dotnet run --project .\Balance\Balance.csproj
```

## 🧩 Browser extension

1. Open `chrome://extensions` or `edge://extensions`.
2. Enable **Developer mode** and select **Load unpacked**.
3. Choose the `BalanceExtension` folder.
4. Reload the tabs you want Balance to control.

No separate build step is needed.

## 📦 Publish

```powershell
dotnet publish .\Balance\Balance.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

Output: `Balance\bin\Release\net8.0-windows\win-x64\publish\`

Keep the generated `Assets` folder next to the executable. Share `BalanceExtension` separately if tab control is needed.

## 🔒 Privacy

Sound detection runs on your PC. The browser extension talks to the app through the local address `127.0.0.1`. Check any diagnostic logs for tab titles before sharing them.

## 🧪 Project status

| Area | Status |
|---|---|
| Sound model loading and inference | Verified on synthesized audio |
| Priority and switching delay | Tested with simulated browser tabs, before later changes |
| Real browser extension use | Needs testing |
| Music vs. video priority | Known issue, fix unverified |
| Calls, games, hotkey and volume restore | Needs testing |

**Limits:** some apps, drivers or websites may not allow their audio to be detected or controlled.

## 🗺️ Roadmap

- [ ] Reliable video-over-music priority
- [ ] Correct app and tab icons
- [ ] Real-world testing across apps and games
- [ ] Frequency-aware ducking

## 🤝 Feedback

Found a bug? Open an issue with what was playing, what you expected and what happened.

---

<div align="center">Built with AI assistance.</div>
