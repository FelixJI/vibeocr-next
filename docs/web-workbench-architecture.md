# Web 工作台 + 原生深宿主

## 目标

VibeOCR Next 的可见主界面由 React/TypeScript/Fluent UI 统一呈现；Windows 平台能力、任务生命周期、Backend 治理、文件与剪贴板访问、更新和诊断仍由 C# 原生宿主管理。Web 不直接访问 Backend、本地文件路径或外网。

## 模块边界

```mermaid
flowchart LR
  UI["React Web 工作台\n路由、表单、可访问性"] -->|"typed command ≤ 64 KiB"| BRIDGE["WebView2 bridge\nbootstrap / execute / subscribe"]
  BRIDGE --> APP["WorkbenchApplication\nrevision、session、状态快照"]
  APP --> HOST["DesktopWorkbenchCommandHandler\nWindows 深宿主"]
  HOST --> NATIVE["文件、剪贴板、截图、快捷键、更新、诊断"]
  HOST --> OWNERS["Image / Batch / PDF / QR / Settings / System owners\n私有状态、generation、取消、资源生命周期"]
  OWNERS --> DOMAIN["Recognition / Batch / PDF / QR workflow"]
  HOST --> BROKER["Resource broker\nopaque 同源只读 lease"]
  BROKER --> UI
```

`WorkbenchApplication` 是稳定 interface。Web 只发送白名单命令并订阅语义状态；C# 拥有 route、任务、持久设置、资源租约与恢复状态。焦点、hover、菜单、未提交表单草稿等纯展示状态归 Web。

Desktop facade 只组合依赖、分派到功能 owner 并统一映射错误；owner 不持有整个 facade。资源授权和模式选择分别由
`WorkbenchResourcesOwner`、`WorkbenchSelectionOwner` 共享，`WorkbenchOperations` 只拥有应用 lifetime、发布和后台操作追踪。
前端按 feature 使用 React lazy，`Pages.tsx` 是兼容导出；纯图片编辑入口只拉取自身生产闭包，不加载 PDF、环境设置、批处理和公式模块。

图像编辑预览由 `ImageCanvasEditor` 按动画帧合并绘制最新草稿；换图、换会话和卸载取消旧帧与拖拽。已提交文档仍是撤销、重做和全尺寸导出的共同来源；交互绘制不编码、不传输整图，只有明确输出或按需检查才编码。

编辑路由消费会话对应的图片、截图、钉图和编辑设置快照，主壳继续读取全局诊断。画布只为当前源图、标注、裁剪、旋转、选区、修补和输出底色等像素依赖合成。手势草稿直接请求下一帧。布局和 DPI 改变实际背板尺寸时重新绘制。换源后只绘制与当前源匹配的解码对象。

结构化结果在当前文本内容上共享只读投影，保留宿主原始区块和行下标。表格网格、列宽和公式输出复用自身输入，悬停与选区更新对应高亮。打开编辑草稿时保留对应结果投影，提交仍由宿主校验旧值和资源身份。文本桥接资源以不可变 URL 为读取身份。到期、撤销和切页继续走现有结果失效路径。

全尺寸导出和自动取字共享同一绘制入口。裁剪范围完整且像素尺寸一致时直接编码现有合成画布，尺寸变化仍走明确的复制阶段。PNG 保留 alpha，JPEG 合成白底，识别副本按现有规则写入排除区。

## 协议不变量

- bridge protocol 与 Desktop↔Runtime 内部 HTTP wire（`contracts/runtime` 的唯一 v2 契约）
  独立版本化，编号相同不代表同一协议。
- 每条消息按 UTF-8 计算不超过 64 KiB。
- 命令是封闭 discriminated union；未知字段、未知 action、错误类型和超限消息 fail closed。
- `revision` 全局单调；旧 session 或旧 revision 的事件被 Web 忽略。
- 图片、二维码、PDF 预览和长文本通过 `https://app.vibeocr/__resource/{opaque-token}` 获取，不进入 JSON，也不暴露本地路径。
- 副作用命令在 WebView 恢复后不自动重放。

每个订阅按 scope 保存最多一个最新槽和一个受保护完成槽，信号 channel 容量一，每个宿主最多一个实际 dispatcher callback。
main 订阅十个 scope。截图编辑订阅 shell、recognition 和 settings，钉图编辑订阅 shell、pinEdit 和 settings。两个编辑窗口的 settings 投影包含主题、编辑偏好、已授权的图片输出目录和编辑偏好读取错误。
历史缺口或多个完成事件合并后，reset→每 scope replace→ready 在同 checkpoint 原子提交当前权威状态，缓冲不超过投影 scope 数。
普通消息仍严格递增 revision。当前错误/完成真值由实际 ViewModel/Workspace 保留到对应新操作或关闭，不由整个 scope 门冻结其他操作。
receipt/error response 与 PDF preview flush 走独立关联通道；reset 完成仍按最终 documents 清理 retiring PDF drain。

小 bootstrap 保留完整响应。聚合快照超过 64 KiB 时，先逐 scope 验证帧上限，再发送带唯一合法 `stateScopes` 的
`stateTransfer: "snapshot"` 启动控制响应，随后复用 reset/replace/ready；bootstrap Promise 在完整事务 ready 后才 resolve。
仅该启动事务允许与控制帧相同的真实 checkpoint。缺 ready 的十秒期限、未知/重复 scope、单帧超限和旧 session 均不提交部分状态。
这里的 ready 是状态快照提交。截图覆盖层另有 `captureScene`：C# 提供冻结桌面的物理几何、surface、截图会话、输入资源/内容 revision，以及 document/bootstrap generation；小响应与 snapshot 控制都携带同一 typed 元数据，TS 在完整快照提交后才经 runtime/viewState/props 使用。

普通产品启动创建原生壳并在首窗就绪后，经同一 `RuntimeDemandCoordinator` 在后台自动准备识别服务（恰一次 prepare/attach）；显式 OCR/计算需求与该后台准备共享唯一 Attempt，完成准备、目录获取、失败与取消，不复制第二套能力真值。本地工具与通用设置不等待该准备过程。

main、截图和钉图窗口的 bootstrap 直接读取原生快照。Runtime 已连接时，bootstrap 和连接回调按服务实例共享有界的目录刷新，经 Settings 单飞门与 revision 通知更新界面。连接更换使旧目录失效。显式 OCR 仍须经原有提交门冻结权威模式和设备。

原生选区从同一次 GDI 冻结画面创建一个背景 BMP，WinUI 解码展示后把同一数组交给 `ScreenshotCaptureScene`，编辑宿主经 `TakeBackground()` 最多领取一次；确认编辑不再重新编码整屏。选区裁剪输入仍单独形成当前修订，快速复制/保存/钉图不创建截图编辑 WebView，取消和替换沿用既有 scene 关闭与 owner 恢复归属。隐藏宿主后的 180ms 等待保留：当前合成场景测量不足以证明所有 DWM/真实宿主可见性条件，不能据此移除等待。

冻结背景在首次 GET 时进入会话的 WinRT 内存流，之后每次 GET 只创建共享同一存储的独立游标。宿主负责未交付的游标，成功交付后由 WebView2 响应引用持有。打包 bundle 继续用同源精确白名单，opaque GET 经过租约检查和可取消缓冲，交付前重检撤销与 TTL。资源响应使用 `no-store`。导航取消旧文档读取，宿主关闭等待在途 deferral 排空。首帧 smoke 记录三类 GET 实际交付的响应、字节和完整缓冲计数。

截图编辑器不再注入 `window` 几何或由宿主轮询 DOM。前端确认对应输入的实际解码尺寸，完成源图画布绘制与冻结背景解码，再在后续 rAF 通过既有 bridge 发送一次 `capture.pixelReady`；解码/绘制失败只发送有界 `capture.pixelFailed` reason。宿主必须匹配当前 bridge session、document/bootstrap generation、surface、截图会话、输入资源和内容 revision，才原生设置 Opacity 揭示。旧、重复、导航后和关闭后的回报不生效。普通主窗 bootstrap-ready 保持原语义；截图只在匹配像素 ready 后重置一次自动恢复预算，十秒首帧期限和 renderer 失败最多自动 reload 一次，再显示可退出的原生恢复入口。导航、替换 bootstrap 和 dispose 撤销旧期限；command receipt 与 PDF preview flush 仍是独立契约。

纯工具首帧测量使用打包应用的 `capture-first-frame-e2e`，三个隔离 App/UDF 冷批次分别 20/1/1 轮，保留 22 行真实原生 editor 的时间、dispatch lag、资源/订阅计数、工作集采样与进程角色。计时终点固定为原生 Opacity 揭示之后；输入开始点是 synthetic GDI capture，不包含人类热键或框选时间。普通启动不创建采样定时器。after 使用保存的 before 冻结预算；完整失败 before 可作为性能基线，但 cleanup、资源及 zero-Runtime 证据失败不能接受。每轮 closed 的工作集采样窗口固定一秒。进程证据按 `runtime_demand_process_probe.ps1` 实际分工：CIM 负责命令行与分类（installer action、supervisor/python-child、WebView 角色）和持久归属登记，结束清理也只终止 CIM 登记过的身份；已确认归属的进程由同一监控进程内的独立任务每 250ms 用 .NET 直接读取真实工作集，不做逐样本全机 CIM 查询；capture-first-frame 握手下每个样本先以 Toolhelp 快照按精确 PID/创建 FILETIME 做有根 census，CIM 命令行到达前即可发现并采样归属子进程，root 首样本回执只在含该身份的完整样本落盘后原子写出。每条样本记录实际读取起止时间，只有整个读取区间落在窗口内才计入；停止监控会等待采样任务退出。仅样本可见、未经 CIM 登记的残留不会被主动终止，清理后仍存活即判失败；ProcessStartTrace 不可用时，短命进程仍可能漏掉，不据此宣称完整进程追踪。工作集增长是门禁证据，不能据此单独归因为浏览器缓存或资源泄漏。混合 DPI/负坐标副屏需要真实硬件证据，浏览器 DPR 测试不替代该验收。

目录繁忙测量使用同一入口的 `--catalog-busy before` 或 `--catalog-busy after`，在独立 App/UDF 中各保留一轮冷、热编辑器。准备随包 Supervisor 和读取权威快照发生在计时前。每轮先暂停真实 Settings 目录单飞门，再用同一合成图和像素握手采集首帧。旧候选在 bootstrap 收到后约四秒放行，再记录原生揭示；after 只在两轮均于放行前完成原生揭示时通过。该证据另存 `catalog416-*`，不纳入 22 行零 Runtime 预算。

## WebView2 与恢复

`e2e/render-dependencies.spec.ts` 用生产 WebAssets 和受控宿主事件对比画布调用、结果解析与全尺寸 PNG 拷贝，证据由 Playwright 附件输出。原生测量使用 `node scripts/smoke_workbench_delivery.mjs --candidate <目录> --work <目录> --mode baseline|after --isolated-render-work`。同一宿主与 Runtime 的两个隔离便携副本分别装载基线及实现后的 WebAssets。记录现场在真实后台操作前后的被动绘制计数、可用的长任务与 JS 堆、受监控进程工作集和 opaque GET。后台操作区间同时包含原生窗口、二维码、PDF 和主题交互。该区间数据不单独归因到 Canvas 或 OCR。精确的表格/公式/导出阶段计数来自显式安装的 Web 探针。

主窗口持有一个 WebView2，截图编辑器按需创建且最多一个；共享应用、资源 broker 与 WebView2 UDF，不池化或预热。替换、会话 detach、识别交接、用户 Closed 和 shutdown 都进入同一个退休屏障：旧 host 订阅与事件 drain、WebView Close 完成后才创建下一窗口。等待后再次验证截图会话与请求 generation，过期/取消的待用 scene 转移或执行一次 owner 恢复并关闭；旧 Closed 不关闭新会话。主窗关闭共享 ShutdownCompletion，App 退出须等待它，失败保留日志并非零退出。独立 `capture-replacement-e2e` 使用真实 WebView disposal gate 验证连续替换、待建取消和 shutdown，并实际 Reload 主窗/editor；该入口不诱发 ProcessFailed，不能替代 renderer crash 实测。主窗口和独立 scene 各持有自己的 WebView2 host。静态资产映射到 `https://app.vibeocr/`，顶层导航限制在产品入口与 hash route；外部导航被拒绝。renderer/browser 故障每个 episode 最多自动恢复一次，连续失败显示原生恢复页，提供重载、导出脱敏诊断和退出。

模块加载失败与已加载组件的 render 异常分别显示。浏览器会缓存失败的动态 import；模块失败提供用户显式“保留草稿并重新加载页面”，
先等待当前及 retiring PDF 首/末草稿得到宿主确认，失败或十秒超时保留草稿且不重载，成功才重载故障文档和完整依赖图。
此入口不会重建整个应用、影响另一窗口或自动重放命令，不自动 reload，也不拼随机 query 绕过 CSP/资产白名单。

## 构建与发布

质量入口依次执行 Web format、lint、typecheck、tests、production build 和离线闭包验证。App 只打包 `WebAssets/dist`；验证器拒绝外链、目录逃逸、source map、TS/TSX、`node_modules`、`unsafe-inline` 和 `unsafe-eval`。真实 smoke 必须启动 publish/package 中的应用并等待 bridge-ready health signal。

## 当前迁移状态

可见 shell、七路由、深宿主、bridge、资源 broker、恢复页和发布闭包已完成切换。Canvas 的选择/形状/文字/隐私标记/裁剪/旋转/撤销重做、批量队列/重排/自动调度说明/分页、PDF 缩略图/多选/分页、二维码 busy/cancel 与受限 URL 打开均已接入；旧 XAML 页面、PreviewHost 和 WebMessageRouter 已删除。

每次 renderer bootstrap 都获得新 session；revision 保持单调，旧页面排队消息由 session 隔离。批量、PDF 与 QR 的 bridge 状态使用有界窗口并保留总数，最坏 Unicode 序列化仍小于 64 KiB。完整候选构建由本仓当前源码产出并绑定单一 Next 产品（Release 外部 `product-identity.json` 与产品内 runtime manifest/component lock），不解析正式 Backend/Protocol Release；打包前 bridge-ready smoke 在隔离副本与独立 WebView2 user-data 上运行，防止运行时 profile 污染候选目录。

真实 Windows 合成输入的就地编辑示例（175% DPI，原生选区与编辑器复用同一场景）：

![截图首帧与就地标注](capture-first-frame.png)
