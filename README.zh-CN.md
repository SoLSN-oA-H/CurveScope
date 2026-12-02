<img src="docs/icon.png" width="96" align="right" alt="">

# CurveScope

[日本語](README.md) | [English](README.en.md) | **中文（简体）** | [한국어](README.ko.md)

自动把 AMD Ryzen 的 **Curve Optimizer** 按核心调校到极限的应用。
在所有核心同时运行的真实状态下寻找极限，即使电脑卡死也会自动进行到最后。

> [!IMPORTANT]
> ### ⚠ 使用前请务必阅读
> 1. **调校期间电脑会卡死几次。** 要找到极限，必须先越过一次极限（大约每个核心一次）。请先保存并关闭正在编辑的文件
> 2. **需要 [PawnIO](https://pawnio.eu/) 驱动。** 用于读写 Curve Optimizer 的值
> 3. **已在 Ryzen 9000 系列（Zen 5）上验证。** 其他 Ryzen（5000 系列及以后）为实验性支持
> 4. **结果以当前的 BIOS 设置为前提**（加速上限、功耗上限、内存设置）。更改其中任何一项后请重新确认

## 特点

<img src="docs/home.zh.png" alt="自动调校进行中的画面（数值为示例）">

<sub>自动调校进行中的画面（数值为示例）</sub>

- **在所有核心同时运行的真实状态下寻找每个核心的极限**：把其他核心设为 0、逐个测量的方法会得到过于乐观的极限（所有核心共用一条电压）。CurveScope 让所有核心保持各自的值，每次只加深一个核心，并用该核心单独负载和全核同时负载两种方式确认
- **嫌麻烦也可以所有核心共用一个值**：在主页选择“All Cores”，所有核心保持同一个值一起加深。BIOS 只需填一个数（All Cores），预计卡死约 2 次
- **可以从已知的值开始**：在主页的“起始值”中，可以输入所有核心同一值，或每个核心各自的值。先在全核同时负载下测试这些值，通过后再从这里加深
- **卡死也不停，完全自动**：测试中电脑卡死后，重启时会记录"哪个核心、哪个值、哪项测试"，并在登录前的锁屏状态下继续。登录后交给窗口继续
- **尽量少卡死**：接近极限时每次只调一级，确认一个核心的极限只需卡死一次。测试按本机最容易失败的顺序重新排列，让失败尽早发生
- **不漏检的测试组合**：y-cruncher 和 Prime95 的 AVX-512 / AVX2 / SSE、单线程和双线程、负载突然进出（突发）、在核心内移动的线程、待机，以及性能下降（时钟拉伸）检查。按核心判断计算错误、WHEA 错误、测试程序崩溃和电脑死机
- **显示剩余时间和"还会卡死几次"的预计**：根据实测的测试时间和已完成核心的结果计算
- **与显卡驱动停止区分开**：紧接在 GPU 驱动错误之后的崩溃，只重测一次，不计入
- **记录不会丢失**：即使强制断电也能保留的写入方式，外加每小时自动备份
- **不写入 BIOS**：只在测试时临时应用值。停止或重启后一定会恢复为 BIOS 的值
- **日常使用也会监视**：未测试时也记录 WHEA 错误、异常重启和 GPU 驱动错误，并附带寻找原因核心的"不稳定核心扫描"
- **四种语言、深色模式**：日本語・English・中文・한국어，无需重启即可切换

<img src="docs/settings.zh.png" width="480" alt="设置界面，按用途分组。大多数情况下保持默认即可">

<sub>设置界面，按用途分组。大多数情况下保持默认即可</sub>

## 下载

从 [Releases](https://github.com/SoLSN-oA-H/CurveScope/releases) 获取 `CurveScope.exe` 并运行即可（无需安装，Windows 10/11 x64）。
Prime95 和 y-cruncher 在首次使用时从官方网站下载（用 SHA-256 校验是否被篡改）。

## 使用方法

1. 按 **"开始自动调校"**。从当前的 BIOS 值（或“起始值”中输入的值）开始，先让所有核心一起加深，再逐个核心调整
2. 电脑卡死时，只需**按电源键重启**。会在锁屏状态下继续
3. 所有核心的极限确定后，**验证**（长时间测试：默认约 37 小时，选"标准"约 20 小时）会自动开始
4. 把 **"3 在 BIOS 中应用"** 显示的值填入 BIOS 的 Curve Optimizer（Per Core 按核心填写；All Cores 只填一个数）。CurveScope 会确认是否生效

## 支持开发者

- [Ko-fi](https://ko-fi.com/SoL5noAH)（信用卡・PayPal）
- [爱发电](https://afdian.com/a/SoL5noAH)（支付宝・微信支付）

## 许可证

GPL-3.0（[LICENSE](LICENSE)），因为用于读写 Curve Optimizer 的 [ZenStates-Core](https://github.com/irusanov/ZenStates-Core) 是 GPL-3.0。使用的组件见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。不包含 Prime95 和 y-cruncher。

CurveScope 与 AMD 无关。Ryzen 和 Curve Optimizer 是 Advanced Micro Devices, Inc. 的商标。
