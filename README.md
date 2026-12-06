# GPU Ultimate OC

**NVIDIA** VRAM overclock + core overclock / undervolt in **one program** (`GpuOC.exe`), nothing to install. It measures real VRAM bandwidth and integrity, stress tests the core with CUDA, and saves the result as an **MSI Afterburner** profile.

*Résumé en français plus bas.*

## Programs

| Program | Role |
|---------|------|
| `GpuOC` | Everything OC: **Full auto** (VRAM, then core tested with that VRAM OC applied, one Afterburner profile), core only (auto OC, auto UV, manual), VRAM only (auto, manual). `S` = settings. |
| `OcStatus` | Read-only: shows whether a VRAM / core OC is active and whether Afterburner applies a profile at startup. `T` = notification-area icon (green = OC active, grey = stock), `D` = start with Windows. |
| `OcApply` | Applies a setting (`--mem`, `--core`, `--lock`) at Windows startup. |

Full details of every mode are in [LISEZMOI.txt](LISEZMOI.txt) (FR + EN).

## Requirements

- Windows 10 / 11, MSI Afterburner installed.
- NVIDIA **GTX 10 series (Pascal) or newer**, desktop or laptop, with **driver 555 or newer** (the clock offsets go through NVML functions added in that driver).
- **Auto undervolt** (and OcApply `--lock`) lock the GPU clock, which NVIDIA only allows from **GTX 16 / RTX 20 (Turing)**. On a GTX 10 card, use the overclock and VRAM modes.

## OC mode (Settings)

- **Standard (gaming)**, the default. Each test step runs a heavy load (used for the measurements), then a longer **game-like load**: bursts of variable size with short gaps, like the frames of a game, scene changes, sudden full-load spikes after an idle gap, and VRAM copies checked on the GPU. Games and benchmarks such as 3DMark Time Spy don't hold full power all the time. In the gaps the GPU climbs to the top of its voltage/frequency curve, and at the next burst the sudden current draw makes the voltage drop. An OC that is "stable" under constant load (FurMark) stays power-limited, never reaches those clocks and never sees those transitions, so it can crash in Time Spy.
- **Stress test**: constant load only (the previous behaviour). Finds a higher OC, but that OC may be unstable in games.

The language (English by default, or French) is also set in Settings. Both choices are saved in `settings.ini`.

## Build

Nothing to install: the C# compiler that ships with Windows is enough.

```
build.bat
```

Builds `GpuOC.exe`, `OcStatus.exe` and `OcApply.exe`.

## Usage

1. Run `GpuOC.exe` and pick a mode (`[1]` Full auto is recommended). No need to reset Afterburner: when the test starts, GpuOC closes it and un-applies its settings (offsets, curve) without touching your profiles. At the end it re-applies your startup settings (Afterburner startup profile, OcApply) and reopens Afterburner if it was open.
   During the test, don't start anything else (games, videos, browser, capture software): it skews the measurements. Don't close the window, and if you're on a laptop, keep it plugged in.
2. When an auto mode ends, pick the setting, the Afterburner profile slot (1 to 5), and whether the profile is applied at Windows startup. The old config file is backed up first.

## Safety

- Original settings are restored at the end, on `Q`, on Ctrl+C or when the window is closed. If you save a new profile at the end, that profile stays applied.
- If the PC crashes, the `*_a_restaurer.txt` files restore everything at the next launch. A reboot also resets the driver.
- **Only one test at a time**: a second `GpuOC` refuses to start while a test is running, and `OcApply` refuses to apply anything during a test.
- The test is short: play for 1 to 2 h before calling an OC stable. Otherwise, lower the offset by 15 to 30 MHz.
- **Use at your own risk**, on an NVIDIA card, with MSI Afterburner installed.

## Français

`GpuOC.exe` regroupe l'OC VRAM et l'OC / undervolt du core. Le **Full auto** fait la VRAM, puis le core testé avec cet OC VRAM appliqué, et enregistre un seul profil Afterburner. Dans les réglages (`S`), deux modes d'OC :
- **Standard (jeux)**, par défaut : charge variable façon jeu ou Time Spy (rafales, creux, pics, copies VRAM). Le réglage trouvé est plus sûr pour jouer.
- **Stress test** : charge constante (l'ancien mode). L'OC trouvé est plus haut mais peut planter en jeu.

La langue se règle aussi dans ces réglages (anglais par défaut). Pas besoin de Reset dans Afterburner : le test le ferme et désapplique ses réglages, puis les réapplique à la fin. Un seul test peut tourner à la fois. Compilation : `build.bat`. À utiliser à tes risques ; joue 1 à 2 h avant de considérer un OC comme stable.
