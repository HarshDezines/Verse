# Verse: kinetic lyrics for Spotify (macOS + Windows)

Verse reads what the Spotify desktop app is playing and pulls time-synced lyrics from LRCLIB. It animates them as kinetic typography that changes style with the song's energy.

## Windows

Download **Verse.exe** from [Releases](https://github.com/HarshDezines/verse/releases/latest) and double-click it. It's one file with no install or login. Windows 10/11 SmartScreen will warn the first time because the app isn't signed: click **More info → Run anyway**.

It reads Spotify through Windows' media controls and listens to system audio for the beat reaction, with no permissions to grant. Right-click anywhere for the menu. F11 is full screen, Ctrl+T floats on top, Ctrl+R reloads lyrics, and the letter keys below work the same.

The Windows app lives in `windows/` (C#, WebView2) and uses the same `web/` engine as the Mac app. GitHub Actions builds it, runs a self-test on Windows, and publishes the exe.

## Build & run (Mac)

Open Terminal in this folder and run:

```bash
./build.sh            # builds build/Verse.app and opens it
./build.sh --install  # also copies it to /Applications
```

You need the Xcode Command Line Tools. If you don't have them, run `xcode-select --install` first.

## First launch: permissions

1. **Automation → Spotify**: macOS asks "Verse wants to control Spotify". Click **Allow**. This lets Verse read the track name and playback position.
2. **Screen & System Audio Recording**: this is optional and only powers the beat reaction. Turn on Verse in System Settings → Privacy & Security, then reopen the app. Without it, Verse still works and guesses the energy from how fast the lyrics move.

Each time you rebuild, the ad-hoc signature changes, so macOS may ask again.

## How it moves

| Energy | Look |
|---|---|
| Calm (quiet, few beats, slow lyrics) | Soft rise, italic serif letters floating up, or typewriter |
| Mid | Uppercase stack with mask wipes, 3D row flips, or slide-and-skew |
| High (loud, dense kicks, fast lyrics) | Slam with overshoot, condensed zoom-in, or letters dropping in one by one. Key words hit with a flash, shockwave ring and RGB glitch |

The colours come from the album art. Each line picks one of three styles for its energy when it starts, so a line never changes style halfway through. Fonts (Instrument Serif, Anton) are bundled under the OFL licence.

## Buttons (bottom right)

- **Visualiser**: what plays when a song has no lyrics: 3D cover card or point cloud.
- **Cover**: dark, blurred album art behind the lyrics.
- **Border** (or `G`): strip glow → smoke glow (soft colour drifting in from the edges) → off.

## Controls

| Key | Action |
|---|---|
| `]` / `[` | Lyrics earlier / later by 0.1 s (hold Shift for 0.5 s). Use this for Bluetooth delay. |
| `0` | Reset sync |
| `⌘R` | Re-fetch lyrics |
| `⌘T` | Float on top |
| `⌃⌘F` | Full screen |
| `⇧⌘A` | Turn beat reaction on/off |
| `D` | Debug overlay (energy, mode, audio levels) |

## Files

- `Sources/main.swift`: the window, menus, the bridge to the web layer, and native fetching
- `Sources/SpotifyPoller.swift`: reads Spotify through AppleScript every 0.5 s
- `Sources/AudioTap.swift`: captures system audio with ScreenCaptureKit and turns it into loudness, bass and kick onsets
- `web/app.js`: the animation engine (layout, timing, modes)
- `web/index.html?demo`: open this in any browser to preview the animation without Spotify
