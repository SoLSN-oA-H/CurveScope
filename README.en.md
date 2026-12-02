<img src="docs/icon.png" width="96" align="right" alt="">

# CurveScope

[日本語](README.md) | **English** | [中文（简体）](README.zh-CN.md) | [한국어](README.ko.md)

Tunes AMD Ryzen **Curve Optimizer** per core, automatically, to the limit.
It searches each core's limit in the real situation — all cores loaded together — and keeps going on its own even when the PC freezes.

> [!IMPORTANT]
> ### ⚠ Read this first
> 1. **The PC will freeze a few times while tuning.** Finding a limit means going past it once (about once per core). Save and close your work first
> 2. **The [PawnIO](https://pawnio.eu/) driver is required.** It is used to read and write Curve Optimizer values
> 3. **Verified on the Ryzen 9000 series (Zen 5).** Other Ryzen CPUs (5000 series and newer) are experimental
> 4. **Results assume your current BIOS settings** (boost limit, power limits, memory settings). Check again after changing any of them

## Features

<img src="docs/home.en.png" alt="Auto tune halfway through (sample values)">

<sub>Auto tune halfway through (sample values)</sub>

- **Finds each core's limit with all cores loaded together**: measuring one core at a time with the others at 0 gives limits that are too optimistic (all cores share one voltage rail). CurveScope keeps every core at its value and moves one core deeper at a time, testing that core alone and all cores together
- **Or just one value for all cores**: choose “All Cores” on the Home tab and all cores go deeper together at the same value. You enter one number in the BIOS (All Cores), and it is expected to cost about 2 freezes
- **Start from values you already know**: under “Start from” on the Home tab, enter one value for all cores or a value per core. Those values are tested first with all cores loaded together, and the search goes deeper from there
- **Fully automatic, even through freezes**: if the PC freezes during a test, CurveScope records which core, which value and which test after the restart, and continues at the lock screen before you sign in. When you sign in, the window takes over
- **As few freezes as possible**: near the limit it moves one step at a time, so pinning a core's limit costs one freeze. Tests are reordered so the ones that failed most often on this PC run first, so a failing step fails early
- **A test mix that does not miss**: y-cruncher and Prime95 with AVX-512 / AVX2 / SSE, one and two threads, bursty load (random stop/start), a thread that moves inside the core, idle, and a performance check for clock stretching. Computation errors, WHEA errors, test program crashes and PC crashes are judged per core
- **Shows the time left and how many freezes to expect**, from measured test times and the cores already finished
- **Tells graphics driver failures apart**: a crash right after a GPU driver error is re-tested once instead of being counted
- **The record survives**: writes that survive a hard power-off, plus an automatic backup every hour
- **Never writes to the BIOS**: values are applied temporarily during tests only. Stop or restart always brings back the BIOS values
- **Watches everyday use too**: records WHEA errors, abnormal restarts and GPU driver errors while no test runs, with an "unstable-core scan" to find the core behind them
- **Four languages, dark mode**: 日本語 · English · 中文 · 한국어, switched without restarting

<img src="docs/settings.en.png" width="480" alt="Settings, grouped by purpose. The defaults work for most people">

<sub>Settings, grouped by purpose. The defaults work for most people</sub>

## Download

Get `CurveScope.exe` from [Releases](https://github.com/SoLSN-oA-H/CurveScope/releases) and run it (no installation, Windows 10/11 x64).
Prime95 and y-cruncher are downloaded from their official sites on first use (checked with SHA-256).

## How to use

1. Press **Start auto tune**. It starts from your BIOS values (or the values under “Start from”), moves all cores deeper together, then one core at a time
2. If the PC freezes, just **restart it with the power button**. The run continues at the lock screen
3. When every core's limit is found, **validation** (long tests: about 37 hours by default, about 20 hours with "Standard") starts by itself
4. Enter the values shown under **3 Apply in BIOS** into the BIOS (Curve Optimizer: per core with Per Core, one value with All Cores). CurveScope confirms that they took effect

## Support the developer

- [Ko-fi](https://ko-fi.com/SoL5noAH) (credit card, PayPal)
- [爱发电](https://afdian.com/a/SoL5noAH) (Alipay, WeChat Pay)

## License

GPL-3.0 ([LICENSE](LICENSE)), because [ZenStates-Core](https://github.com/irusanov/ZenStates-Core), used to read and write Curve Optimizer values, is GPL-3.0. Components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Prime95 and y-cruncher are not included.

CurveScope is not affiliated with AMD. Ryzen and Curve Optimizer are trademarks of Advanced Micro Devices, Inc.
