# CC-Image

本地图像处理工具，waifu2x-caffe 的现代继任者：推理基于 ncnn + Vulkan，Nvidia/AMD/Intel 显卡通用， CPU 兜底。
附带格式转换和批量重命名功能。

术语表见 [GLOSSARY.md](./GLOSSARY.md)；关键决策见 [docs/adr/](./docs/adr/)；规格与工单见 [.scratch/image-upscale/](./.scratch/image-upscale/)。

## 构建（Windows）

前置：Visual Studio 2022（C++ 桌面开发 + "C++ CMake 工具"组件）、Vulkan SDK、.NET 8 SDK。标准安装下脚本自动探测工具链；便携/非标准安装用环境变量覆盖（`IU_VS_PATH` / `IU_CMAKE` / `IU_DOTNET`）。

```powershell
git submodule update --init --recursive

# 引擎（ncnn + Vulkan + CPU）→ bld\iu_engine.dll
# （另有测试缝薄壳 bld\cc-image.exe，仅自动化测试用，不随发布分发）
scripts\engine-build.bat

# GUI（WPF，.NET 8）→ CC-Image.exe
dotnet build gui\CcImageGui.csproj -c Release

# GUI 测试（纯 C# 模块与引擎调用适配器缝，不依赖 WPF）
dotnet test tests\GuiTests\CcImageGui.Tests.csproj -c Release

# 一键打包 portable zip（引擎融合进单文件，输出 dist\vX.Y.Z\）
powershell -ExecutionPolicy Bypass -File scripts\package.ps1 -Version vX.Y.Z
```

## 构建（Linux）

图形界面是 WPF，仅 Windows 提供；Linux 只构建引擎命令行与测试缝（`bld/cc-image`、`bld/libiu_engine.so`）。

前置：C++17 编译器、CMake ≥ 3.16、Ninja、Vulkan 开发包（如 Debian/Ubuntu 的 `libvulkan-dev`）与 Vulkan 驱动；测试另需 Python 3 与 `pytest` / `Pillow` / `numpy`。

```bash
git submodule update --init --recursive

# 引擎（ncnn + Vulkan + CPU）
scripts/engine-build.sh

# 测试（默认取 bld/cc-image，可用 IU_ENGINE 覆盖）
python3 -m pytest tests -q
```

模型目录 `models/` 不入库：可手动放置，或安装 PowerShell 7 后执行 `pwsh scripts/fetch-models.ps1`。

## 模型获取

```powershell
powershell -ExecutionPolicy Bypass -File scripts/fetch-models.ps1
```

| 模型（清单 id） | 来源 | 许可 / 再分发 |
| --- | --- | --- |
| `waifu2x_upconv_7_art` / `waifu2x_cunet` / `waifu2x_upconv_7_photo` | nihui/waifu2x-ncnn-vulkan release | MIT |
| `realcugan-pro` / `realcugan-se` | nihui/realcugan-ncnn-vulkan release | MIT |
| `digital-art-4x` | upscayl/upscayl resources | Upscayl 官方允许再分发 |
| `realesr-general-x4v3`（含 `-low` / `-mid` / `-high`） | xinntao/Real-ESRGAN v0.2.5.0 权重经 pnnx 转换 | BSD-3 |
| `realesrnet-x4plus` | xinntao/Real-ESRGAN v0.1.1 权重经 pnnx 转换 | BSD-3 |
| `mangajanai-1600p-2x` / `mangajanai-1600p-4x` | the-database/MangaJaNai v1.0.0 ONNX fp16 权重（1600p 档）经 pnnx 转换 | CC BY-NC 4.0（非商业） |

### 导入自己的模型

1. 在 `models/` 下新建子目录（目录名与下面的 `dir` 一致），放入 ncnn 转换出的 `.param` 与 `.bin`
2. 在 `models/manifest.conf` 追加一块（字段规则见下），保存后重启程序
3. 模型会出现在列表里（按名称 A-Z 排序；不写 `denoise` 时降噪固定为「无」并灰置）

```conf
model my-model            # 必填：清单 id（也是命令行 -m 与 setting.ini 记录的值）
display my-model          # 列表显示名，同时用作产物文件名里的模型段
group general             # 分组标记（当前界面按 A-Z 平铺，此字段仅作记录）
arch compact              # 推理内核：waifu2x | cugan | rrdb | compact
dir my-model              # models/ 下的子目录名
scale 4                   # 原生倍率，可写多行声明多个倍率
prepad 10                 # 预填充像素：单值 = 所有倍率同值；也可按倍率写 `prepad 2 18`
in data                   # 网络输入 blob 名（取自 .param）
out output                # 网络输出 blob 名（取自 .param）
tileauto realesrgan       # 自动 tile 策略：upconv | cunet | cugan | realesrgan
denoise none my-model     # 档位 none/low/mid/high → 该架构的权重变体 token；不写 = 不支持降噪
```

权重文件名由 `arch` 决定（`<token>` 取自 `denoise` 行）：

| arch | 权重文件（放在 `models/<dir>/` 下） | token 示例 |
| --- | --- | --- |
| `waifu2x` | `noise<token>_scale2.0x_model.param` / `.bin`（仅支持 2x） | `0` / `1` / `2` / `3` |
| `cugan` | `up<倍率>x-<token>.param` / `.bin` | `no-denoise` / `denoise3x` |
| `rrdb` / `compact` | `<token>.param` / `.bin` | 直接就是文件名 |

降噪档位「自动」需要该模型 无/低/中/高 **四档齐备**，否则界面不提供「自动」项。

## 许可

代码采用 MIT + No Capture License（MITNC-1.1，源码可见、非 OSI 开源）；第三方组件与打包模型许可见 [NOTICE.md](./NOTICE.md)。
