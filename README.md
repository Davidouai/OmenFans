# OmenFans

A small Windows tool for HP OMEN laptops: it shows the processor and graphics card temperatures, and controls their fans. Nothing else.

<img src="docs/screenshot.png" width="534" alt="OmenFans window: processor fan in Auto, graphics card fan set by hand">

## Usage

Download `OmenFans.exe` from the [Releases](../../releases/latest) page and run it. There is nothing to install. Windows asks for administrator rights because the HP BIOS requires them. The exe is not signed, so SmartScreen may show a warning.

The top of each card shows the temperature and the current fan speed. The slider and the text below it show your setting.

Each fan has its own slider and its own **Auto** switch, so one can stay automatic while you set the other.

- Move a slider to set that fan yourself, from 800 rpm up to full speed. All the way to the left stops the fan.
- The **−** and **+** buttons change the speed by 100 rpm. Hold them to go faster.
- Turn **Auto** back on to hand that fan back to the laptop.

Closing the window puts both fans back in Auto. Keep it open or minimized to hold a setting: OmenFans checks the real speeds and restores your setting if the BIOS takes over.

## Safety

- As soon as one fan is set by hand, OmenFans watches the heat. From 95 °C on the processor or 87 °C on the graphics card, it speeds the fans up step by step, only as much as needed, then returns to your setting as it cools down.
- Both fans go straight to full speed only if it becomes critical (100 °C or 91 °C), or if a temperature can no longer be read.
- If the tool crashes, the BIOS takes over again by itself (after 2 minutes on the tested model).

## Compatibility

Only tested on an **OMEN 15-en1xxx** (board 88D1, Ryzen 5 5600H, RTX 3060). Other OMEN laptops may work, with no guarantee. Reading the temperatures requires an AMD processor with integrated graphics and an NVIDIA graphics card.

Use at your own risk. Do not run it at the same time as OmenMon or OMEN Gaming Hub.

## How it works

No kernel driver: the fans are controlled through the HP BIOS WMI interface, and the temperatures come from the AMD (ADL) and NVIDIA (NVML) drivers already installed.

## Building

`build.cmd` produces `OmenFans.exe` with the C# compiler that ships with Windows. `test.cmd` runs the logic tests without touching the fans.

## Credits

The HP BIOS commands were identified thanks to the [OmenMon](https://github.com/OmenMon/OmenMon) project. This is an independent project, not affiliated with HP.
