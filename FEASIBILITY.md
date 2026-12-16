# Windows 高刷新率 WinUI 3 PDF 阅读器：技术可行性论证

日期：2026-12-15  
验证环境：Windows 11 Pro for Workstations（Build 26300，x64）  
配套代码：`FeasibilityPoc/`、`PdfiumBench/`（本目录下）

## 1. 结论

**按需求清单——WinUI 3 界面、PDF 与应用自适应深色模式、单页/双页/连续滚动、快速跳页、目录读取——技术可行，且本目录中的可运行原型已经验证了功能与核心性能路径。**

原型采用 WinUI 3（Windows App SDK 2.7.2）+ PDFium 161.0.8206，在 2880×1800、200% 缩放、
60 Hz/120 Hz 显示器上实测：

- 54 页中文样张连续滚动 8 秒（1600 DIP/s）：60 Hz 下 480 帧、60.02 FPS；120 Hz 下 960 帧、120.05 FPS；
  两个刷新率下均没有超过 1.5×刷新周期的长帧。
- 481 页、30.7 MB 的 `symbols-a4.pdf`（TeX Live 文档）：120 Hz 下 960 帧、120.08 FPS，同样没有长帧，
  说明性能路径不依赖“短文档”这一前提。
- 需求清单中的功能均已实现并通过真实 UI 操作验证：自动跟随系统深浅色、PDF 页面同步反色、三种阅读模式、
  页码跳转、181 项目录书签跳转。另验证了 `/Rotate 90` 页面、文件选择器与窗口缩放重排。

但需要把“已验证”和“产品化保证”分开：

1. 本机只验证了 60 Hz 与 120 Hz；144/165/240 Hz 需要目标硬件继续验证，架构上建议为 144 Hz 以上保留
   `SwapChainPanel` 独立渲染路径（见第 5 节）。
2. 帧时间取自 `CompositionTarget.Rendering` 的合成回调，不是 PresentMon/ETW 级别的最终显示时间线；
   验收时应换成显示端仪器。
3. 这里验证的是需求清单中的“阅读/导航”范围。macOS 预览的完整能力（缩放、文本选择与搜索、批注、
   表单、打印、分享等）是另一个量级的产品范围，不能由这份原型直接背书。

因此结论是：**立项可行，阅读核心与 UI 技术路线成立；但要达到“所有 PDF、所有高刷设备都稳定满帧”的
产品承诺，还需要完成轮询、分块/渐进渲染、进程隔离与硬件矩阵验收。**

## 2. 验证环境与版本

| 项目 | 本次实测值 |
|---|---|
| CPU / 内存 | Intel Core Ultra 5 226V（8 逻辑处理器）/ 15.6 GB |
| GPU | Intel Arc 130V |
| 显示 | 2880×1800，200% 缩放，支持 48–120 Hz；测试时切换 60 Hz 与 120 Hz |
| 应用窗口 | 2560×1680 物理像素（1280×840 DIP），A4 页宽约 1844 物理像素 |
| 操作系统 | Windows 11 Pro for Workstations，Build 26300，x64 |
| UI 框架 | WinUI 3 / Windows App SDK 2.7.2（2026-12-08 最新稳定版） |
| .NET | .NET 10（SDK 10.0.405），自包含非打包部署 |
| PDF 引擎 | PDFium 161.0.8206，`bblanchon.PDFium.Win32` NuGet 包 |
| 构建方式 | `dotnet build -c Release -p:Platform=x64`，无需 Visual Studio |

Windows App SDK 2.7.2 为写作时的最新稳定版本；WinUI 3 现在也支持直接用
`dotnet new` 创建和构建项目，因此命令行工具链不依赖 Visual Studio。[^1][^2][^3]

## 3. 原型与功能实证

### 3.1 界面

界面完全由 WinUI 3 原生控件组成：Mica 背景[^11]、`TitleBar` 沉浸式标题栏、主题资源字典、
`TreeView` 目录、分段模式切换、自定义圆角按钮、页面阴影和居中页面舞台。没有 WebView、
Electron 或自绘 HTML 层。界面主题与 PDF 页面都由同一个有效主题驱动，切换时一起生效。

![连续滚动（深色主题，目录已展开）](shot-continuous-dark.png)

### 3.2 功能验证结果

| 需求/行为 | 原型实现 | 实测验证 |
|---|---|---|
| 应用自适应深色模式 | `ThemeDictionaries` + `ActualThemeChanged` + Mica + 标题栏按钮配色 | 系统主题跟随；浅色/深色截图；标题栏与 Mica 同步 |
| PDF 自适应深色 | 页面随有效主题重新光栅化并做像素颜色变换；切换后只重渲染可见页 | 同一页在浅/深主题下分别渲染，正文可读；位图与图表存在颜色失真（见风险） |
| 单页模式 | 居中单页 + 左右翻页按钮 / 滚轮 / 键盘 | 经 UIA 操作切换，页面居中显示 |
| 双页模式 | 封面单独，之后 1-2、3-4… 配对；两侧翻页 | 跳至第 20 页显示 20/21 对开；浅/深主题截图 |
| 连续滚动 | `ScrollViewer` + `ItemsRepeater` 虚拟化 + 视口预取 | 滚动与跳页均可用；见第 4 节性能数据 |
| 快速跳页 | 页码 `TextBox` + 跳转按钮，Enter 触发，范围校验 | 输入 20 → 第 20 页；输入 999 → 提示“请输入 1 到 54 之间的页码”，当前页不变 |
| 读取 PDF 目录 | `FPDFBookmark_GetFirstChild/GetNextSibling/GetTitle`，解析 Dest/Action | 54 页样张得到 181 个目录节点；点击“第 2 部分”跳到第 10 页；点击附录跳到第 54 页 |
| 页面旋转 | `FPDFPage_GetRotation` + 逆旋转渲染 | `/Rotate 90` 的独立测试 PDF 横向显示、方向正确 |
| 打开文件 | `FileOpenPicker` + `InitializeWithWindow` | 点击“打开”出现原生文件选择框 |
| 窗口缩放 | 180 ms 防抖后重算页面宽度并重排/重渲染 | 调整窗口尺寸后进程正常响应，无错误条 |

![双页模式（浅色）](shot-double-light.png)

![双页模式（深色）](shot-double-dark.png)

![旋转 90° 的测试页面](shot-rotated.png)

实现要点：

- `TreeView` 的节点内容必须提供 `DataTemplate` 并绑定到 `TreeViewNode.Content` 的属性；直接把 UI 元素
  作为节点内容会显示类型名。原型使用 `OutlineItemTemplate` 绑定 `Content.Title`。
- 目录递归必须防环。PDFium 文档明确提醒畸形文档可能存在循环书签引用；原型维护访问集合、最大深度
  和节点上限。书签/目标 API 见 PDFium 文档[^9]。
- PDFium 的页宽/页高已包含页面固有旋转，而 `FPDF_RenderPageBitmap` 仍按原始方向绘制。原型传给渲染
  函数的是 `(4 - rotation) & 3`；传 0 会出现内容侧躺，传正 rotation 会变成倒置。
- 文件名、路径、标题都用 UTF-8/UTF-16 正确编码；原型用 UTF-8 文件路径与 UTF-16LE 书签标题。

## 4. 性能实测

### 4.1 连续滚动帧时间

测试命令（Release）：

```text
FeasibilityPoc.exe <pdf> --benchmark --seconds 8 --speed 1600 --out bench.json
```

测试方法：在连续滚动模式中，每帧由 `CompositionTarget.Rendering` 取得时间戳，并按设定速度调用
`ScrollViewer.ChangeView`，同时记录 UI 合成回调间隔。长帧定义为超过 `1.5 / 刷新率`
（60 Hz 为 25 ms，120 Hz 为 12.5 ms）。页面宽度按窗口适合宽度计算并包含页缓存。

| 文档 | 刷新率 | 帧数 | 平均 FPS | 平均帧间隔 | P95 | P99 | 最大 | 长帧数 | 平均页面渲染* |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 54 页中文样张 | 60 Hz | 480 | 60.02 | 16.662 ms | 17.596 ms | 18.134 ms | 18.904 ms | 0 | 41.7 ms |
| 54 页中文样张 | 120 Hz | 960 | 120.05 | 8.330 ms | 8.570 ms | 8.923 ms | 10.073 ms | 0 | 42.7 ms |
| 481 页 `symbols-a4.pdf` | 120 Hz | 960 | 120.08 | 8.328 ms | 8.648 ms | 9.139 ms | 10.128 ms | 0 | 36.2 ms |

\* 页面渲染耗时在后台 `Task.Run` 内统计，包含 PDFium 光栅化、CPU 深色变换（如启用）、
`SoftwareBitmap` 创建；不含 UI 线程上传。它与滚动帧间隔并行发生，不直接相加到帧预算。

原始数据：`bench-ui-60-release.json`、`bench-ui-120-release.json`、`bench-symbols-120.json`
及对应的 `.intervals.csv`。测试期间显示的刷新率由 Win32 `EnumDisplaySettings` 读取并写入
`targetRefreshHz`。

**如何解读**：在 120 Hz 下，页面字节在 UI 线程之外完成渲染，滚动由 XAML 合成器推进；即便 42.7 ms
的页面渲染远慢于 8.33 ms 的帧预算，只要预取及时、每帧只提交滚动和一个 20 ms 以内的 UI 任务，
画面仍能保持 120.08 FPS。硬件上 120 Hz 是本次实际切换并验证的最高刷新率；本机不支持 144 Hz 以上。

### 4.2 PDFium 微基准

`PdfiumBench` 直接链接原型引擎源码，在 1600 像素页宽、12 页、512 像素分块下测得：

| 模式 | 整页 PDFium 渲染中位数 | 平均 | P95 | 最大 | 20 个分块合计中位数 |
|---|---:|---:|---:|---:|---:|
| 普通 | 10.64 ms | 14.45 ms | 28.98 ms | 32.42 ms | 24.41 ms |
| 深色（CPU 变换） | 18.84 ms | 22.92 ms | 37.24 ms | 39.83 ms | 31.28 ms |

（文件：`bench-sample.json`、`bench-sample-dark.json`。）

结论：PDFium 单页光栅化本身通常只有 10–30 ms；原型的深色 CPU 像素变换让中位数增加约 8.2 ms，
说明**颜色变换应该移到 GPU 合成阶段**。分块总和高于整页（约 2 倍）是因为每块都要重新进入页面绘制
路径；分块的价值在于降低单次延迟、可取消和渐进显示，而不是减少总 CPU 时间。

### 4.3 打开与预处理

- 54 页中文样张：应用日志中 `OpenDocumentAsync` 用时约 0.24 s（元数据 + 181 项目录 + 首次布局）。
- 481 页、30.7 MB 的 `symbols-a4.pdf`：打开到可操作约 2.26 s；同时启动时一次性创建了完整
  `TreeView` 目录。产品化时应把目录改为按需展开，并在 UI 线程之外解析目录。

## 5. 推荐的产品架构

原型已经验证了“先做对、再证明能跑满 120 Hz”的路径。产品化建议如下：

```text
┌──────────────── WinUI 3 UI 进程 ────────────────┐
│ TitleBar / Mica / 主题资源 / 命令栏 / 目录 / HUD │
│  单页 / 双页 / 连续滚动 状态机                    │
│  页面视口（阶段 1：XAML 虚拟化；阶段 2：          │
│  SwapChainPanel/Win2D 页面画布，独立渲染线程）    │
└───────────────┬─────────────────────────────────┘
                │ 请求页/块 + 优先级
┌───────────────▼───────────────┐   共享内存 BGRA/纹理
│ 渲染引擎进程（可多个）          │◄──────────────────►
│ PDFium（单进程内串行）          │  取消/进度/错误
│ 页元数据 · 目录 · 分块 · 渐进  │
│ Job Object / 受限令牌隔离       │
└───────────────────────────────┘
```

### 5.1 UI 层

- 外壳继续使用 WinUI 3 的 Mica、`TitleBar` 与主题资源。主题切换同时刷新外壳和页面缓存；
  支持“跟随系统 / 浅色 / 深色”和“PDF 页面是否反色”的独立选项（产品化建议）。
- 页面视口可先用**已验证**的 XAML `ScrollViewer + ItemsRepeater + SoftwareBitmapSource` 路径，
  它依赖 XAML 合成器的异步滚动，UI 线程不需要逐帧布局页面。[^4]
- 若要在 144/165/240 Hz 或 4K 高缩放下也给出硬保证，增加自绘页面画布（`SwapChainPanel` +
  Win2D / Direct2D 或独立 Direct3D 渲染线程），页面上传直接到 GPU 纹理，滚动与缩放由自己的帧时钟
  驱动。[^5] XAML 继续负责工具栏、目录、弹层与无障碍。切勿把整个界面都改成自绘控件，除非性能
  测试证明有必要。
- 页面视口按块虚拟化：可见块立即请求，视口上下各预取 1–2 屏；离开范围的任务按优先级取消或丢弃。

### 5.2 渲染引擎

- **PDFium 的线程模型**：官方头文件写明所有 PDF API 都应按单线程调用；若跨线程使用，必须用互斥量
  保证任意时刻只有一个 PDFium 调用。[^6] 原型用一个进程内的全局锁串行化全部 PDFium 调用。
  产品化时优先把 PDFium 放进独立工作进程：
  - UI 进程永不加载 PDFium；损坏/恶意文档导致的崩溃不会带垮阅读器。
  - 渲染进程以受限令牌/Job Object 运行，限制文件、网络与子进程访问；崩溃后自动重建。
  - 需要多核并行时使用进程池（每个进程有独立的 PDFium 全局状态），通过共享内存传递块；这是
    PDFium 线程模型下自然的扩展方式。
- **分块与渐进**：整页渲染适合原型，不适合保证低延迟。使用 PDFium 的裁剪矩阵渲染 512–1024 像素块；
  使用 `FPDF_RenderPageBitmap_Start/Continue` 与 `IFSDK_PAUSE` 在用户快速滚动或缩放时暂停
  长时间渲染。[^7] 先以低分辨率完成可见区域，再在空闲时细化。
- **优先级与缓存**：请求键 = 文档 + 页 + 缩放 + 旋转 + 主题；按离视口中心距离排序；LRU 以
  GPU/CPU 像素预算而不是页数计。预取窗口随滚动速度变化（快速滚动时先降低分辨率）。
- **零拷贝上传**：原型的 `SoftwareBitmap` 路径经过 DataWriter 和 WinRT 位图复制。产品化页面画布
  应让 PDFium 直接绘制到可上传的 BGRA 缓冲，再以 D3D 纹理/共享表面提交，减少副本与 UI 线程等待。
- 保留密码输入（PDFium 支持加密文档）、`/Rotate`、`CropBox`、用户单位和页面标签；原型已处理
  旋转与基本页尺寸。

### 5.3 PDF 深色模式

- 应用外壳：WinUI 主题资源与系统主题事件，原型已经实现。
- 页面内容：原型验证了“主题切换 → 清空可见页缓存 → 重新渲染”的控制流程。CPU 像素变换只适合
  验证，因为 PDFium 的 `FPDF_COLORSCHEME` 只能强制路径/文本的颜色，容易丢失图表和颜色语义，
  而且只在渐进接口中提供；因此它更适合作为辅助的“高对比/单色”模式，而不是唯一深色实现。[^8]
- 产品化应把颜色变换做成页面画布合成阶段的 GPU 着色器：
  - 默认智能模式：保持色相/相对饱和度，翻转感知亮度，白底变深色、深色文字变浅色；
  - 原稿模式：白底保持原样；
  - 图片/图表保护：对高饱和区域按内容自适应，提供“仅文字/矢量反色”或“页面不反色”开关；
  - 切换主题只重建 GPU 效果参数，不重新光栅化整页。
- 保留用户可访问的“原始页面”选项，避免照片、签名和色彩关键内容失真。暗色 PDF 的视觉质量没有
  数学上的唯一最优解，应准备一组包含文字、矢量图、照片、扫描件和表单的视觉回归样本。

### 5.4 导航、目录与状态

- 三种模式共享“当前逻辑页”。双页模式封面单独，之后按奇偶配对；切换模式保持当前页。
- 连续滚动使用前缀和位置表维护页偏移；跳转优先使用 PDF 目标页和顶部坐标，其次才回退到页首。
  原型只跳到页首，产品化应尊重目录目标的 `/XYZ` 等纵坐标。
- 目录按需展开并配合节点懒加载；对循环、空标题、无目标项和远程目标做降级。
- 快速跳页要接受页面标签（例如罗马数字、带前缀页码）并显示“第 n 页 / 共 N 页”；非法输入保持
  当前页。原型已实现物理页码与范围校验。

## 6. 风险、边界与对策

| 风险/边界 | 依据 | 对策 |
|---|---|---|
| 144 Hz 以上未实测 | 本机最高 120 Hz | 用 `SwapChainPanel`/独立渲染线程替代 XAML 页面上传；在 144/165/240 Hz 目标机上用 PresentMon/ETW 验收 |
| “所有 PDF 都满帧”不可由单个基准证明 | 页面复杂度差异大；本原型整页渲染均值 36–43 ms，页面间有波动 | 分块、渐进、按优先级取消、低清占位；公开支持的最低硬件条件 |
| 快速抛滚时出现空白页 | 预取窗口有限，整页渲染延迟达数十 ms | 低分辨率即时填充、块级预取；滚动帧率与页面内容完成度分别监控 |
| PDFium 崩溃/安全问题 | PDFium 非线程安全；复杂/恶意文档可能触发解析缺陷 | UI/渲染进程隔离、受限令牌、Job Object、崩溃重启、模糊测试 |
| 深色模式图片/图表失真 | 原型 CPU 反色会让位图、彩色图表变色 | GPU 着色器 + 内容自适应 + 原稿开关 + 视觉回归样本 |
| UI 线程仍要承担上传 | 原型的 `SetBitmapAsync` 在 UI 线程；本机已通过 120 Hz，但不是零成本 | 阶段 2 把上传移到 GPU/合成路径；每帧 UI 预算不超过约 2 ms |
| 内存占用随缩放/DPI 增长 | 1844×2607 页约 19 MB；4K 高缩放下更大 | 以像素预算管理的 LRU、块缓存、预取窗口自适应、限制极端页面尺寸 |
| 完整“macOS 预览”功能差距 | 原型仅覆盖阅读/导航需求 | 分阶段加入缩放、文本选择/搜索、打印、批注、表单、无障碍；不要把这些当作已达到 |
| 打开超大文档/目录阻塞 | 481 页文档打开约 2.26 s，完整目录在 UI 线程构建 | 后台解析、目录懒加载、进度与取消、虚拟化目录 |
| 分发与合规 | PDFium 为 BSD-3-Clause，含 FreeType/LittleCMS/libjpeg-turbo 等第三方组件 | 生成第三方许可清单并随安装包分发；评估 MSIX/MSIX 签名、更新与商店合规 |

## 7. 从原型到产品：阶段与验收

### 阶段 1：可交付的阅读 MVP（建议）

- 产品化外壳与图标/品牌；缩放（适合宽度、适合页面、百分比）与缩放锚点；
- 分块 + 渐进渲染；后台解析目录；进程隔离；密码输入；内存预算；
- 在目标硬件上完成显示端帧率验收；本报告中的 54/481 页测试作为回归基准。

### 阶段 2：与 macOS 预览对齐的常用能力

- 文本选择/复制、搜索、链接跳转、缩略图侧栏；
- 打印、页面标签、最近文件、设置、快捷键与无障碍；
- 若需要，再评估批注、表单填写和签名。  
  这些能力都能在现有 WinUI 3 + PDFium 路线上实现，但工作量和测试范围远大于本原型。

### 建议的定量验收标准

以下阈值应在“明确硬件 + 明确测试脚本”下定义：

1. 在缓存已预热、连续滚动/跳页/切换模式的脚本中，最长 10 秒窗口内：
   - 显示端帧率的中位数不低于刷新率的 99%；
   - 1% low FPS 不低于刷新率的 95%；
   - 超过 2 个刷新周期的帧为 0，超过 1 个刷新周期的帧占比 < 0.5%。
2. 首次可见页在 300 ms 内出现（本地、缓存冷启动）；目录与页数在 1 s 内可操作（大文档可放宽）。
3. 输入到显示的 P95 延迟 < 50 ms（鼠标滚轮/触控板/翻页键）。
4. 连续滚动 200 页后，工作集（含 GPU 共享内存）有明确上限，例如 < 800 MB。
5. 损坏/畸形 PDF 不导致 UI 进程退出；渲染进程崩溃可自动恢复。

本次原型达到的是第 1 项的回调级近似（60/120 Hz 测试均 0 长帧）以及功能/交互可用；
没有代替最终显示端仪器与硬件矩阵测试。

## 8. 复现与产物

构建、运行与基准命令见 [README.md](README.md)。本次验证的主要产物：

| 文件 | 内容 |
|---|---|
| `FeasibilityPoc/` | WinUI 3 原型源码（约 1300 行主页面 + 引擎封装） |
| `FeasibilityPoc/Core/PdfiumDocument.cs` | PDFium 互操作、目录、渲染、旋转、深色变换 |
| `PdfiumBench/` | 可复现的 PDFium 微基准 |
| `samples/feasibility-sample.pdf` | 54 页中文样张（181 项目录，含矢量图与位图） |
| `samples/rotated/rotated.pdf` | `/Rotate 90` 方向测试 |
| `bench-ui-60-release.json` | 60 Hz 连续滚动结果 |
| `bench-ui-120-release.json` | 120 Hz 连续滚动结果 |
| `bench-symbols-120.json` | 481 页复杂文档 120 Hz 结果 |
| `bench-sample.json` / `bench-sample-dark.json` | PDFium 普通/深色微基准 |
| `shot-*.png` | 原型界面截图 |

说明：测试用 `symbols-a4.pdf` 来自 TeX Live 2026 文档副本，版权归原作者；本目录不包含该文档，
只保留测试结果 JSON。

## 9. 参考

[^1]: Microsoft, *What's new: SDK, WinUI, tools*（截至 2026-12-08，最新稳定版 Windows App SDK 2.7.2）. https://learn.microsoft.com/windows/apps/whats-new/whats-new-for-developers
[^2]: Microsoft, *Get started with WinUI*（WinUI 3 原生桌面 UI 框架与分发方式）. https://learn.microsoft.com/windows/apps/get-started/winui-get-started-overview
[^3]: Microsoft, *Introducing dotnet new WinUI templates*（2026-05-12）. https://devblogs.microsoft.com/ifdef-windows/introducing-dotnet-new-templates-for-winui/
[^4]: Microsoft, *Attached layouts*（Windows 滚动由合成器异步处理，不依赖 UI 线程逐帧布局）. https://learn.microsoft.com/windows/apps/design/layout/attached-layouts
[^5]: Microsoft, *Using Win2D without built-in controls*（`CanvasSwapChainPanel` 与独立渲染）. https://learn.microsoft.com/windows/apps/develop/win2d/using-win2d-without-built-in-controls
[^6]: PDFium, `public/fpdfview.h`（“None of the PDFium APIs are thread-safe… via a mutex or similar”）. https://raw.githubusercontent.com/chromium/pdfium/main/public/fpdfview.h
[^7]: PDFium, `public/fpdf_progressive.h`（渐进渲染与暂停接口）. https://raw.githubusercontent.com/chromium/pdfium/main/public/fpdf_progressive.h
[^8]: PDFium, `public/fpdfview.h` 中 `FPDF_COLORSCHEME` 与 `public/fpdf_progressive.h` 中带配色方案的渐进渲染接口. https://raw.githubusercontent.com/chromium/pdfium/main/public/fpdfview.h
[^9]: PDFium, `public/fpdf_doc.h`（书签、动作与目标页 API）. https://raw.githubusercontent.com/chromium/pdfium/main/public/fpdf_doc.h
[^10]: bblanchon, *pdfium-binaries*（Windows 预编译 PDFium NuGet 二进制来源与版本）. https://github.com/bblanchon/pdfium-binaries
[^11]: Microsoft, *Mica*（Windows 11 材质与回退）. https://learn.microsoft.com/windows/apps/design/style/mica
