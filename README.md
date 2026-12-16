# Luma PDF

**Luma PDF** 是一款面向 Windows 11 原生体验打造的现代化高刷新率 PDF 阅读与批注应用，基于 **WinUI 3（Windows App SDK 2.7）**、**.NET 10** 与 **PDFium** 构建。界面遵循微软 Fluent Design 与 Mica 材质规范，在菜单结构与高频快捷键设计上吸收了 macOS「预览（Preview）」的高效阅读工作流。

<p align="center">
  <img src="FeasibilityPoc/Assets/AppIcon.png" alt="Luma PDF Icon" width="112" />
</p>

---

## 核心特性

- **原生 WinUI 3 多标签页与高刷流畅渲染**
  - Windows 11 Mica 沉浸式多标签页标题栏（全屏阅读时标签栏常驻，支持 `Ctrl+Tab` / `Ctrl+Shift+Tab` 切换与拖拽打开文件）。
  - 后台串行 PDFium 光栅化管线 + 视口虚拟分块（Tile）高清重绘，在 60 Hz / 120 Hz 屏幕上保持丝滑滚动与缩放，打开超大 PDF 不卡顿、不闪退。
- **灵活阅读视图与手势缩放**
  - 支持**连续滚动**、**单页**、**双页对开**三种阅读模式，以及顺/逆时针页面旋转。
  - 以当前屏幕阅读内容为锚点的中心缩放，完整支持**精准触控板双指捏合缩放**与 `Ctrl + 滚轮` 缩放。
- **智能主题跟随与 PDF 页面自适应反色**
  - 应用界面默认跟随 Windows 系统深浅色主题，PDF 页面反色默认联动应用主题，也可独立手动开关。
- **三层增强目录（TOC）解析与自适应侧边栏**
  - 针对标准 PDF 书签、LaTeX `hyperref` 命名锚点以及未嵌入书签的 LaTeX 讲义/论文标题层级提供三层回退提取。
  - 采用原生 `SplitButton` + `SplitView` 侧边栏架构（支持边缘自由拖拽调宽、向左磁吸阻尼自动收起、窄窗口分屏自动切换抽屉模式）与原生 `PagerControl` 页码导航控件。
- **一体化侧边栏矢量文本检索**
  - 按 `Ctrl+F` 或点击顶栏右侧搜索按钮一键呼出侧边栏全文检索，支持中英文实时搜索、大小写匹配（`Aa`）、全词匹配、`Ctrl+E` 以所选内容查找与上下文片段高亮预览。
- **PDF 标准批注与多步撤销/重做**
  - 支持**高亮**、**下划线**、**删除线**与**便签（Sticky Note）**批注，直接以 PDF 标准批注对象原地保存（`Ctrl+S`）或另存为副本，与其他主流 PDF 阅读器互通。
  - 基于 PDF `/NM` 唯一批注标识实现**多步撤销（`Ctrl+Z`）与重做（`Ctrl+Y` / `Ctrl+Shift+Z`）**，支持侧边栏批注总览筛选、颜色切换、编辑备注与显隐开关。

---

## 常用快捷键

| 功能 | 快捷键 |
|---|---|
| 打开文件 / 新建标签页 | `Ctrl+O` |
| 保存批注 / 另存为 | `Ctrl+S` / `Ctrl+Shift+S` |
| 关闭当前标签页 / 切换标签页 | `Ctrl+W` / `Ctrl+Tab` |
| 撤销批注 / 重做批注 | `Ctrl+Z` / `Ctrl+Y`（或 `Ctrl+Shift+Z`） |
| 查找文本 / 下一个 / 上一个 | `Ctrl+F` / `Ctrl+G`（`F3`） / `Ctrl+Shift+G`（`Shift+F3`） |
| 使用所选文本查找 | `Ctrl+E` |
| 放大 / 缩小 / 实际大小 / 适合窗口 | `Ctrl+=` / `Ctrl+-` / `Ctrl+0` / `Ctrl+9` |
| 连续滚动 / 单页 / 双页模式 | `Ctrl+1` / `Ctrl+2` / `Ctrl+3` |
| 目录栏 / 缩略图栏 / 批注栏 / 隐藏侧栏 | `Ctrl+Alt+3` / `Ctrl+Alt+2` / `Ctrl+Alt+4` / `Ctrl+Alt+1` |
| 高亮 / 下划线 / 删除线 / 便签工具 | `Ctrl+Ctrl/Shift 菜单或 Ctrl+Shift+H / U / K / N` |
| 文档检查器（元数据信息） | `Ctrl+I` |
| 跳转到指定页码 / 返回与前进历史 | `Ctrl+Alt+G` / `Ctrl+[`、`Ctrl+]` |
| 全屏阅读 / 快捷键帮助 | `F11` / `F1` |

---

## 环境要求与构建说明

### 运行环境
- **操作系统**：Windows 10（1809+）/ Windows 11 x64（推荐 Windows 11 以获得完整 Mica 材质效果）
- 免安装版（GitHub Releases 中的 `LumaPDF-v1.1.0-win-x64.zip`）为自包含部署，**无需**额外安装 .NET 或 Windows App SDK 运行时，解压后运行 `LumaPDF.exe` 即可。

### 从源码编译
需要安装 **.NET 10 SDK（10.0.x）**：

```powershell
# 1. 还原依赖并编译 Release 版本
dotnet build .\FeasibilityPoc\FeasibilityPoc.csproj -c Release -p:Platform=x64

# 2. 生成自包含免安装发布目录
dotnet publish .\FeasibilityPoc\FeasibilityPoc.csproj -c Release -p:Platform=x64
```

生成的免安装可执行文件位于：
`FeasibilityPoc\bin\Release\net10.0-windows10.0.26100.0\win-x64\publish\LumaPDF.exe`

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
| `FeasibilityPoc/Core/` | PDFium P/Invoke 封装、三层目录提取器、全文检索与批注引擎 |
| `FeasibilityPoc/Controls/` | 高清虚拟分块页面画布（`PdfPageSurface`）与搜索片段高亮控件 |
| `FeasibilityPoc/Assets/` | Windows 11 Fluent 风格多尺寸应用图标资源 |
| `PdfiumBench/` | 命令行性能微基准与自动化回归测试套件 |
| `samples/` | 测试用中文多页样张、旋转页面样张及 LaTeX 生成脚本 |
| `scripts/` | 图标生成脚本（`Generate-AppIcon.ps1`）与可选本地代码签名脚本（`Sign-Release.ps1`） |
| `FEASIBILITY.md` | 早期高刷新率合成与 PDFium 渲染架构可行性论证报告 |

---

## 开源与第三方组件声明

- **PDFium**：遵循 BSD-3-Clause 许可（通过 `bblanchon.PDFium.Win32` Apache-2.0 预编译包集成）。
- **Windows App SDK / WinUI 3**：由 Microsoft 提供并遵循其对应软件许可条款。
