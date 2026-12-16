# Generates the Chinese sample PDF used for feasibility screenshots and scrolling tests.
# Requires a TeX Live installation with xelatex, ctex, hyperref, tikz and Windows CJK fonts.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$texPath = Join-Path $here 'feasibility-sample.tex'
$tex = @'
\documentclass[11pt,a4paper,fontset=windows]{ctexart}
\usepackage[margin=2.1cm,top=2.4cm,bottom=2.4cm]{geometry}
\usepackage{graphicx,xcolor,booktabs,tikz,hyperref,amsmath,amssymb,array}
\usepackage{fancyhdr}
\hypersetup{colorlinks=true,linkcolor=blue!45!black,urlcolor=blue!45!black,citecolor=blue!45!black,
  bookmarksnumbered=true,bookmarksopen=true,pdftitle={Luma PDF 技术可行性样张},pdfauthor={Luma PDF prototype}}
\definecolor{accent}{HTML}{3557B7}
\definecolor{soft}{HTML}{EEF3FF}
\ctexset{section={format=\Large\bfseries\color{accent}},subsection={format=\large\bfseries}}
\pagestyle{fancy}\fancyhf{}
\fancyhead[L]{\small Luma PDF 技术可行性样张}
\fancyhead[R]{\small\leftmark}
\fancyfoot[C]{\small\thepage}
\renewcommand{\headrulewidth}{0.4pt}
\setlength{\parskip}{0.35em}
\title{\textbf{\Huge Luma PDF 技术可行性样张}\\[10pt]
  \large 高刷新率、自适应深色模式与原生 WinUI 3 阅读体验验证}
\author{Luma PDF 可行性原型 \quad\texttt{Feasibility Prototype}}
\date{2026 年 12 月}
\begin{document}
\maketitle
\thispagestyle{empty}
\begin{center}
\begin{minipage}{0.86\linewidth}
\vspace{1.2em}
\textbf{摘要}\quad 本样张用于验证 Windows 端 PDF 阅读器原型的功能与性能路径。
文档包含中文正文、多级目录书签、矢量图形、表格以及位图插图，共约六十页，
用于覆盖 PDFium 元数据读取、连续滚动、目录跳转、单页/双页模式与暗色页面渲染等测试场景。
原型界面采用 WinUI 3 与 Mica 材质，页面光栅化运行在后台线程，UI 线程只负责合成与输入。
\end{minipage}
\end{center}
\vfill
\begin{center}
\includegraphics[width=0.92\linewidth]{chart.png}
\end{center}
\vfill
\clearpage
\tableofcontents
\clearpage
\newcounter{sec}
\loop
\stepcounter{sec}
\section{阅读引擎的工程模型（第 \thesec 部分）}
\subsection{页面布局与渲染分层}
现代 PDF 阅读器的流畅度并不只取决于光栅化速度。一次上下滚动至少涉及输入采样、滚动位移、
页面位图缓存、GPU 纹理上传和桌面合成器提交五个阶段。只要其中任一阶段在 UI 线程上阻塞超过
一个刷新周期，用户就会观察到掉帧。以 60 Hz 为例，每帧预算为 16.7 毫秒；在 120 Hz 屏幕上，
这一预算缩小到 8.3 毫秒。因此，页面渲染必须与 UI 线程解耦，并且只对可视区域及其邻近页面做工作。

PDFium 的公开头文件明确指出所有 API 都应在单线程中调用，或者由调用方用互斥量保证任意时刻
只有一个调用在进行。这意味着“多线程同时渲染同一文档”并不可行，正确的扩展方式是进程池，
或者把单个 PDFium 渲染线程串行化，再使用取消与优先级来避免慢页面阻塞交互。

\subsection{三种阅读模式的状态模型}
单页模式以页为最小导航单位，适合投影和精细阅读；双页模式按照封面单独、之后奇偶配对的策略
组织对开页；连续滚动模式则把所有页面按垂直堆叠排列，并通过视图锚点跟踪当前页。三种模式共享
同一个“当前逻辑页”状态，切换模式时保持阅读位置。快速跳页输入首先被钳制到合法页范围，再映射到
对应模式的滚动目标或对开页起点。

\subsection{自适应深色模式的两种对象}
应用外壳的深色模式跟随 Windows 主题，通过主题资源与 Mica 背景实现即时切换。PDF 页面内容则
是另一层问题：文档本身通常固定为白底，需要在显示阶段做颜色变换，而不能修改源文件。可选的实现
包括 PDFium 的平涂配色方案、自研像素变换以及 GPU 着色器。原型先使用 CPU 像素变换验证流程，
产品形态应把变换迁移到合成阶段的像素着色器，使每帧成本与窗口面积相关而不是与整页面积相关。

\subsection{目录读取与快速跳页}
目录书签由 PDFium 的 \texttt{FPDFBookmark\_GetFirstChild}、\texttt{FPDFBookmark\_GetNextSibling}
与 \texttt{FPDFBookmark\_GetTitle} 递归读取；书签目标则通过 \texttt{FPDFBookmark\_GetDest} 或
\texttt{FPDFBookmark\_GetAction} 解析为从零开始的页索引。由于真实世界的 PDF 可能存在循环书签，
读取器必须维护已访问集合与最大深度。快速跳页需要同时处理数字输入、非法输入、空文档以及跳转到
末页等边界情况。

\begin{table}[h]
\centering
\begin{tabular}{@{}p{0.21\linewidth}p{0.35\linewidth}p{0.35\linewidth}@{}}
\toprule
\textbf{阶段} & \textbf{60 Hz 预算} & \textbf{120 Hz 预算} \\
\midrule
输入与滚动位置更新 & 1--2 ms & 0.5--1 ms \\
页面光栅化（后台） & 10--25 ms/页 & 10--25 ms/页 \\
纹理上传（每页） & 2--5 ms & 2--5 ms \\
GPU 合成提交 & 1--3 ms & 0.5--2 ms \\
\bottomrule
\end{tabular}
\caption{滚动帧内工作与帧间工作必须分开计算。}
\end{table}

\subsection{排版密度与字形回退}
中文 PDF 既要测试内嵌字体，也要测试未嵌入字体。原型使用 TeX Live 的 ctex 宏包与 Windows
字体生成测试样张，包含宋体正文、黑体标题、倾斜与粗体、数学符号以及等宽代码。渲染器需要在
不同字号下保持标点挤压、行距与表格对齐。对于扫描件与照片页面，渲染路径还需要正确处理图像
色彩空间与透明度。
\begin{figure}[h]
\centering
\includegraphics[width=0.72\linewidth]{chart.png}
\caption{同一张位图在连续滚动中的解码与缓存路径。}
\end{figure}
\begin{quote}
验证原则：先在真实硬件上测量，再对瓶颈做架构选择。没有测量支撑的“丝滑”只是主观描述。
\end{quote}

\subsection{矢量图形与高密度内容}
PDF 中的每一页都可能混合文字、路径、渐变、透明度与位图。轻量文本页的渲染成本很低，但包含
数百条路径或大尺寸图像的页面会显著变慢。连续滚动时，理想策略是先以低分辨率完成可见区域的
首次填充，再在空闲时以完整分辨率细化。渲染任务应当可取消、可降级，并且不阻塞更新的可见区域。
\begin{center}
\begin{tikzpicture}[scale=0.92,every node/.style={font=\small}]
\draw[rounded corners=8pt,fill=soft,draw=accent!40] (0,0) rectangle (12,4.2);
\draw[->,thick,accent] (0.7,1.0) -- (11.2,1.0) node[right,black] {滚动位移};
\draw[->,thick,accent] (0.7,1.0) -- (0.7,3.6) node[above,black] {帧时间};
\foreach \x/\h/\c in {1.7/0.9/accent!35,3.2/1.4/accent!45,4.7/1.1/accent!55,6.2/2.2/accent!65,7.7/1.7/accent!75,9.2/1.2/accent!85,10.7/0.8/accent!95}{
  \fill[\c] (\x,1.0) rectangle ++(0.8,\h);
  \draw (\x,0.8) -- ++(0.8,0);
}
\draw[dashed,red!70!black,thick] (0.7,2.55) -- (11.5,2.55) node[right,black] {16.7 ms};
\end{tikzpicture}
\end{center}

\subsection{内存预算与缓存淘汰}
在 200\% 缩放的 2880$\times$1800 屏幕上，一页 A4 文档按适合宽度渲染约需要 1600$\times$2260 像素，
即每页约 14.5 MB 的 BGRA 数据。若缓存 32 页，仅 CPU 位图就超过 460 MB；GPU 侧还可能有另一份
纹理。因此不能无限缓存全分辨率页面，必须设置像素预算、预取窗口和最近最少使用淘汰策略。
可复用的测试方法是：先正向快速滚动到文档末尾，再反向滚动回来，记录第二次经过相同页面时的
渲染命中率与掉帧分布。

\subsection{输入通路与滚动惯性}
触控板、鼠标滚轮、键盘翻页与滚动条拖拽应进入同一套导航语义。Windows 上的精确触控板手势会
产生高频位移事件，滚动位移最好由合成器线程或专用渲染线程驱动，而不是逐帧经过布局系统。
若滚动动画每帧都触发 XAML 布局，页面数量越多，布局传播的代价越大；虚拟化布局与独立滚动层
可以避免这一成本。

\subsection{验证指标与判定标准}
原型使用 \texttt{CompositionTarget.Rendering} 记录合成回调间隔，统计平均值、95 分位与
超过两个刷新周期的长帧。这并不能替代硬件级 ETW 与 PresentMon/PresentMon 风格的显示时间线，
但足以在开发早期快速发现 UI 线程上的明显阻塞。产品验收时应同时采集显示端 VSync 时间、
应用呈现时间以及输入到显示延迟，并覆盖不同 DPI、不同页面复杂度与不同刷新率。

\ifnum\value{sec}<18 \repeat
\section*{附录：验证清单}
\addcontentsline{toc}{section}{附录：验证清单}
\begin{enumerate}
  \item 打开 60 页以上中文 PDF，读取多级目录并跳转到任意书签。
  \item 在单页、双页、连续滚动之间切换，保持当前页不变。
  \item 输入页码并回车，跳转到合法页；非法输入不改变当前页。
  \item 切换 Windows 浅色/深色主题，应用外壳与 PDF 页面同步自适应。
  \item 连续滚动时记录帧间隔、长帧数量、页面渲染耗时与预取命中率。
\end{enumerate}
\vfill
\begin{center}\small 本样张由 LaTeX 生成，仅用于技术可行性验证。\end{center}
\end{document}
'@
Set-Content -LiteralPath $texPath -Value $tex -Encoding utf8
Push-Location $here
try {
    & xelatex -interaction=nonstopmode -halt-on-error -jobname=feasibility-sample feasibility-sample.tex | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'xelatex pass 1 failed' }
    & xelatex -interaction=nonstopmode -halt-on-error -jobname=feasibility-sample feasibility-sample.tex | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'xelatex pass 2 failed' }
    Write-Output "Generated $here\feasibility-sample.pdf"
}
finally {
    Pop-Location
}
