# Luma PDF

**Luma PDF** 是一款面向 Windows 11 原生体验打造的高刷新率多窗口、多标签 PDF 阅读与批注应用，基于 **WinUI 3（Windows App SDK 2.7）**、**.NET 10** 与 **PDFium** 构建。界面严格遵循微软 Windows 11 Fluent Design 与三层 `Mica Alt` 材质层级规范，同时内置**微软 Windows 11 规范 / Apple macOS「预览（Preview）」规范**双轨可切换菜单栏。

<p align="center">
  <img src="FeasibilityPoc/Assets/AppIcon.png" alt="Luma PDF Icon" width="112" />
</p>

---

## 核心特性

- **单进程多窗口、多标签页与高刷流畅渲染**
  - Windows 11 `Mica Alt` 沉浸式多标签页标题栏：支持新建独立窗口（`Ctrl+N`）、将标签页拖拽撕出为新窗口、全屏阅读标签栏常驻、拖拽打开 PDF，以及单进程任务栏图标合并。
  - 后台串行 PDFium 光栅化管线 + 视口虚拟分块（Tile）高清重绘，在 60 Hz / 120 Hz+ 屏幕上保持丝滑滚动与缩放，打开超大 PDF 不卡顿、不阻塞 UI。
- **双轨菜单栏规范实时切换（`帮助 > 菜单栏规范`）**
  - **Microsoft Windows 规范（默认）**：100% 遵循 Windows 11 / WinUI 3 菜单顺序、单选圆点（`RadioMenuFlyoutItem`）、多选对勾、省略号（`…`）语义与 `Alt` 助记键规范。
  - **Apple macOS 预览规范**：菜单分组、文案与高频快捷键完整对齐 macOS `预览.app` 阅读工作流。
- **Word 风格左侧「导航窗格」与右侧「详细信息窗格」**
  - **导航窗格（`Ctrl+Alt+1`）**：内置原生 `SelectorBar`（`缩略图 | 目录 | 批注 | 搜索`）与原生 `AutoSuggestBox` 常驻矢量全文检索（支持大小写 `Aa`、全词匹配、`Ctrl+E` 以所选内容查找及跨标签状态保持），支持边缘自由拖拽调宽、向左磁吸自动收起与窄窗口 Acrylic 抽屉浮层自适应。
  - **详细信息窗格（`Ctrl+I`）**：基于原生 `SelectorBar` + `Expander` 构建 `常规 | 安全 | 版式` 三分区属性检查器，支持 PDF 元数据、加密与操作权限明细、ISO/ANSI/JIS 标准纸型自动识别、多单位（cm / mm / in / pt）尺寸换算及一键在文件资源管理器中定位。
- **四模式阅读视图、系统强调色选区与主题联动**
  - 支持**连续滚动**、**单页**、**双页对开**与**双页连续滚动（双列）**四种视图及页面旋转；完整支持屏幕中心锚定缩放、**精准触控板双指捏合缩放**与 `Ctrl + 滚轮` 缩放。
  - PDF 文本选区高亮实时跟随 Windows 系统主题强调色；应用深浅色与 PDF 纸面护眼反色默认智能联动，亦可独立手动控制。
- **PDF 标准批注与多步撤销/重做**
  - 支持**高亮**、**下划线**、**删除线**与**便签（Sticky Note）**批注，直接以 PDF 标准批注对象原地保存（`Ctrl+S`）或另存为副本，与其他主流 PDF 阅读器互通。
  - 基于 PDF `/NM` 唯一批注标识实现**多步撤销（`Ctrl+Z`）与重做（`Ctrl+Y` / `Ctrl+Shift+Z`）**。
- **无障碍与 Windows 11 对比度主题合规**
  - 支持系统高可见度双色键盘焦点环、全界面 UI Automation（讲述人）语义播报、批注色卡非颜色对勾选中指示，以及 Windows 11 高对比度主题（水生 / 沙漠 / 黄昏 / 夜空）适配。

---

## 常用快捷键

| 功能 | 快捷键 |
|---|---|
| 新建标签页 / 新建窗口 / 打开文件 | `Ctrl+T` / `Ctrl+N` / `Ctrl+O` |
| 保存批注 / 另存为 | `Ctrl+S` / `Ctrl+Shift+S` |
| 关闭当前标签页 / 关闭当前窗口 / 切换标签页 | `Ctrl+W` / `Ctrl+Shift+W` / `Ctrl+Tab` |
| 撤销批注 / 重做批注 | `Ctrl+Z` / `Ctrl+Y`（Apple 规范：`Ctrl+Shift+Z`） |
| 在导航窗格中搜索 / 下一个 / 上一个 | `Ctrl+F` / `F3` / `Shift+F3` |
| 使用所选内容查找 | `Ctrl+E` |
| 放大 / 缩小 / 实际大小 / 自动适合 / 适宽 | `Ctrl+=` / `Ctrl+-` / `Ctrl+0` / `Ctrl+9` / `Ctrl+8` |
| 连续 / 单页 / 双页对开 / 双页连续（双列） | `Ctrl+1` / `Ctrl+2` / `Ctrl+3` / `Ctrl+4` |
| 显示或隐藏导航窗格 / 缩略图 / 目录 / 批注 | `Ctrl+Alt+1` / `Ctrl+Alt+2` / `Ctrl+Alt+3` / `Ctrl+Alt+4` |
| 显示或隐藏详细信息窗格（检查器） | `Ctrl+I` |
| 高亮 / 下划线 / 删除线 / 高亮并编辑笔记 / 便签 | `Ctrl+Shift+H` / `U` / `K` / `Ctrl+Alt+N` / `Ctrl+Shift+N` |
| 转到页码 / 历史后退与前进 | `Ctrl+G`（Apple 规范：`Ctrl+Alt+G`） / `Alt+←`、`Alt+→` |
| 全屏阅读（标签栏常驻） / 快捷键帮助 | `F11` / `F1` |

---

## 环境要求与构建说明

### 运行环境
- **操作系统**：Windows 10（1809+）/ Windows 11 x64（推荐 Windows 11 以获得完整 `Mica Alt` 材质效果）
- 免安装版（GitHub Releases 中的 `LumaPDF-v1.2.0-win-x64.zip`）为自包含部署，**无需**额外安装 .NET 或 Windows App SDK 运行时，解压后运行 `LumaPDF.exe` 即可。

### 从源码编译
需要安装 **.NET 10 SDK（10.0.x）**：

```powershell
# 1. 还原依赖并编译 Release 版本
dotnet build .\FeasibilityPoc\FeasibilityPoc.csproj -c Release -p:Platform=x64

# 2. 生成自包含免安装发布目录
dotnet publish .\FeasibilityPoc\FeasibilityPoc.csproj -c Release -p:Platform=x64
```

生成的免安装可执行文件位于：
`FeasibilityPoc\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\publish\LumaPDF.exe`

### 运行自动化验证与微基准（`PdfiumBench`）

```powershell
dotnet build .\PdfiumBench\PdfiumBench.csproj -c Release -p:Platform=x64
$bench = ".\PdfiumBench\bin\x64\Release\net10.0\win-x64\PdfiumBench.exe"

& $bench --verify-phase2       # 分块渲染一致性、链接命中与中文文本层校验
& $bench --verify-annotations  # 批注创建/持久化与 /NM 多步撤销重做校验
& $bench --verify-search       # 大小写/全词/中日韩全文检索与片段高亮校验
```

---

## 仓库目录结构

| 路径 | 说明 |
|---|---|
| `FeasibilityPoc/` | Luma PDF WinUI 3 桌面端主工程（输出程序集 `LumaPDF.exe`） |
| `FeasibilityPoc/Core/` | PDFium P/Invoke 封装、元数据与纸型解析、三层目录提取器、全文检索与批注引擎 |
| `FeasibilityPoc/Controls/` | 高清虚拟分块页面画布（`PdfPageSurface`）、侧栏调宽手柄与搜索片段高亮控件 |
| `FeasibilityPoc/Services/` | 单进程多窗口管道协调器（`SingleInstanceCoordinator`）与任务栏 AUMID 标识服务 |
| `FeasibilityPoc/Assets/` | Windows 11 Fluent 风格多尺寸应用图标资源 |
| `PdfiumBench/` | 命令行性能微基准与自动化回归测试套件 |
| `samples/` | 测试用中文多页样张、旋转页面样张及 LaTeX 生成脚本 |
| `scripts/` | 图标生成脚本（`Generate-AppIcon.ps1`）与可选本地代码签名脚本（`Sign-Release.ps1`） |
| `FEASIBILITY.md` | 早期高刷新率合成与 PDFium 渲染架构可行性论证报告 |

---

## 开源与第三方组件声明

- **PDFium**：遵循 BSD-3-Clause 许可（通过 `bblanchon.PDFium.Win32` Apache-2.0 预编译包集成）。
- **Windows App SDK / WinUI 3**：由 Microsoft 提供并遵循其对应软件许可条款。
