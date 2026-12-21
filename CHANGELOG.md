# Changelog

## 0.10.2

### Features

- **workbench:** 优化批量识别、结果预览与表格校对体验 (#460) (d64a8b6)
- **workbench:** 优化截图钉图取字、结果编辑、表格布局与模型复用 (#459) (3a334c6)

## 0.10.1

### Bug Fixes

- **update:** 为 Velopack 增加分阶段超时和多镜像下载回退 (#457) (984d36d)

## 0.10.0

### Features

- **ocr:** 支持本地 VL 文档解析、PDF 选页校对和结构导出 (#455) (55a0f62)
- **ocr:** 支持本地 VL 区域识别与独立设备选择 (#454) (3661849)
- **ocr:** 升级 PP-DocLayoutV4 并保留结构读序和四边形 (#453) (9e44394)
- **models:** 按需准备识别模型并支持无权重便携产品 (#452) (58e171a)

### Bug Fixes

- **import:** 统一编辑器与宿主的整批接收和确认 (f175054)
- **capture:** 防止旧截图收尾释放新截图的占用和窗口等待 (#421) (be4768e)
- **editor:** 修复窄框拖动误缩放并提前读取截图背景 (#413) (3231260)

### Performance

- **pdf:** 优先发布当前页结构并按需加载配图 (#442) (abcb9e9)
- **image:** 在解码时缩小不透明 PNG 和 BMP (#441) (03d7f09)
- **runtime:** 固定已验证的 CPU 文字识别线程数 (#443) (e276736)
- **upload:** 移除上传字节数组的中间复制 (#439) (3d046a8)
- **ocr:** 复用预处理器已编码的参考 PNG (#438) (0ec2190)
- **ocr:** 先发布识别结果并按需加载配图 (db07232)
- **image-conversion:** 在宿主完成批量图像转换 (db0219d)
- **workbench:** 解耦首帧与目录刷新并复用冻结截图缓冲 (0315eb4)
- **pdf:** 对已确认的单页旋转应用页差量 (07a4206)
- **workbench:** 减少画布重绘和结果资源重复处理 (#426) (28c722f)

### Dependencies

- **runtime:** 升级产品依赖并还原 MinerU 分片的物理页坐标 (#451) (5ca4706)

## 0.9.6

### Features

- **pdf:** 分开文档总览与逐页详情，缩短导入、预览和截图保存等待 (#411) (236d615)

## 0.9.5

### Features

- **workbench:** 支持多方向长截图与表格校对、复制和导出 (#404) (2c14768)
- **update:** 显示应用更新下载进度 (#376) (cb306af)

### Bug Fixes

- **ci:** 镜像只推送稳定发版标签 (#407) (cf0da0e)
- **ci:** 修复 Gitee 镜像令牌用户名认证 (#406) (4546210)
- **ocr:** 配图存储不可读时保留识别文本 (#385) (f1cd7dc)
- **ocr:** 回收写入中断的配图和任务配额 (#402) (c1b1dfb)
- **pdf:** 调度写入时保持健康检查和取消可响应 (#401) (488fa8c)
- **export:** 保留空配图正文并避免重复输出图注 (#398) (11edb72)
- **export:** 保留结构识别的标题和公式 (#400) (ea3814b)
- **ocr:** 在任务结果序列化前保存 MinerU 配图 (#397) (2a001ec)
- **export:** 如实报告只有路径的缺失配图 (#396) (6b13c11)
- **ci:** 依赖锁变化时重建 MinerU 契约环境 (#395) (f5a1dd8)
- **jobs:** 在识别设备队列移除任务后结束等待 (#394) (6b640a6)
- **ocr:** 保留图表正文中的比较式与实体文本 (#393) (10d3623)
- **export:** 阻止过长的 Excel 单元格覆盖原文件 (#392) (ae0ec26)
- **client:** 按响应头和字节限额读取识别配图 (#390) (d36714b)
- **migration:** 保留含损坏编码的旧配置 (#389) (d3479ac)
- **codes:** 按请求配色渲染条形码 (#388) (d0d2c5f)
- **jobs:** 重试输入复制后响应请求取消 (#387) (a9a7000)
- **export:** 嵌入 HTML 配图时保留 OCR 原文 (#386) (36beca1)
- **pdf:** 回收启动失败的工作进程 (#384) (ffe5a83)
- **pdf:** 在同一租约内提交写入并生成响应快照 (#383) (7f8273f)
- **runtime:** 保留 Office 导出原文并修复 PDF 请求等待 (#382) (df3f36b)
- **ui:** 修复跨屏画布清晰度并统一工作台底色 (#381) (d30f808)
- **workbench:** 改善框选与识别校对并修复 PDF 文字层刷新 (#380) (047b6be)

### Performance

- **codes:** 复用二维码的已编码矩阵 (#391) (9304253)

### Dependencies

- **runtime:** 升级识别与工作台依赖并精简构建工具链 (#408) (c5549bb)
- **dotnet:** 升级 SDK 11 并适配 WinRT 集合 (#379) (52b508f)

## 0.9.4

### Bug Fixes

- **desktop:** 持续显示悬浮工具栏当前按钮的悬停轮廓 (#374) (7d5d314)
- **conversion:** 隔离离页重入后的图像准备与导出归属 (#372) (db2ee8a)
- **batch:** 冻结批次参数并隔离请求失败与旧回调 (#371) (44e4ea9)
- **runtime:** 在运行期联合回收终态作业资源 (#370) (e2e92f1)
- **runtime:** 限制上传读取并回滚首次暂存失败 (#366) (704abcd)
- **bridge:** 统一工作台状态投影并约束命令参数 (#368) (eecffaf)
- **jobs:** 结清取消作业并统一子项终态 (#369) (2cd2611)
- **export:** 保全已有 OCR 导出并限制并发写盘 (#365) (48f781d)

## 0.9.3

### Features

- **settings:** 框选动作栏工具可配置 (#351) (3a4797c)
- **capture:** 精简框选动作栏并新增四角快捷键角标 (#350) (36d388a)
- **web:** 动作区重组并规范两排分工 (#349) (f028b50)
- **web:** 编辑工具栏按家族分组精简第一排 (#348) (39bbd65)
- **ui:** 统一贴图命名为钉图 (#347) (1f3fdb2)

### Bug Fixes

- **ci:** 消除重复匹配预算测试超时并优化候选上传 (#354) (543fe5d)
- **dev:** 将 HTML 入口计入联调资源重建判断 (#352) (75dd3dc)
- **desktop:** 修复悬浮工具栏焦点异常并补全即时操作反馈 (#346) (034d8b2)
- **workbench:** 整合识别参数与高级选项的模型档位语义 (#345) (14b3463)
- **app:** 首窗后自动准备识别服务，消除首次计算冷等 (#344) (4c301d8)

## 0.9.2

### Features

- **settings:** 框选动作栏工具可配置 (#351) (3a4797c)
- **capture:** 精简框选动作栏并新增四角快捷键角标 (#350) (36d388a)
- **web:** 动作区重组并规范两排分工 (#349) (f028b50)
- **web:** 编辑工具栏按家族分组精简第一排 (#348) (39bbd65)
- **ui:** 统一贴图命名为钉图 (#347) (1f3fdb2)

### Bug Fixes

- **dev:** 将 HTML 入口计入联调资源重建判断 (#352) (75dd3dc)
- **desktop:** 修复悬浮工具栏焦点异常并补全即时操作反馈 (#346) (034d8b2)
- **workbench:** 整合识别参数与高级选项的模型档位语义 (#345) (14b3463)
- **app:** 首窗后自动准备识别服务，消除首次计算冷等 (#344) (4c301d8)

## 0.9.1

### Features

- **webview2:** 移除随包运行库改用系统 Evergreen + 依赖变更验证清单 (#339) (789818f)
- **dev:** 新增产品候选完整应用联调入口 dev_runtime.ps1 (#338) (f4c2f7d)
- **pdf:** 实现按需浏览与分阶段文字层检测 (#332) (3299818)
- **runtime:** 收敛随包运行时与设备设置 (#324) (9b2d996)
- **recognition:** 使用 MinerU 官方 SDK 替换自写解析传输客户端 (#313) (ae3148d)
- **update:** 自定义更新源预置 ghfast.top 镜像快捷填入 (#310) (4d5e0b3)

### Bug Fixes

- **ci:** 便携增量 E2E 外部写入边界纳入 Velopack 日志轮转备份 (#343) (022cd3e)
- **ci:** 修复便携增量 E2E 回退钩子完整启动 UI 的外部写入越界 (#341) (5c402ee)
- **pdf:** 复用文字层资源并保全保存恢复 (#331) (c1eba7b)
- **portable:** 随包运行依赖并闭合产品启动与更新验证 (#330) (c69b525)
- **recognition:** 收敛推理依赖并修复 CPU 与 DirectML 路径 (#322) (58f2edd)
- **workbench:** 双击 bbox 跳转结果区行编辑并修复悬浮工具栏悬停反馈 (#311) (931d782)

### Performance

- **pdf:** 有界预取下一批并完整回收识别资源 (#333) (7f86ffe)
- **capture:** 优化长截图状态机与拼接分配 (#329) (400027d)
- **capture:** 复用冻结底图并保持工具按需运行 (#323) (49713b5)

### Dependencies

- **deps:** 统一运行依赖单一事实源并对齐 numpy 产品约束 (#337) (47dbb03)
- **runtime:** 升级 MinerU 4.2.3 并补齐 SDK 合同装配链路 (#336) (68b1926)
- 全量升级三端依赖并同步 WindowsAppSDK 2.7.0 门槛 (#335) (7ecaf62)

## 0.9.0

### Features

- **runtime:** 统一推理 Worker 空闲退出与持久运行 (#305) (1dc24f8)

### Bug Fixes

- **shell:** 修正关闭/最小化到托盘语义并修复主窗进托盘后悬浮工具栏失联 (#306) (cfc050e)

### Dependencies

- 全量升级三端依赖并切换 pymupdf-lite 2.0 (#307) (a3506df)

## 0.8.6

### Features

- **settings:** 显示环境维护与安装诊断并修复高缩放预览 (#300) (c4bbfd2)
- **runtime:** 支持同一环境按需增减 CUDA 并独立选择设备 (#299) (36a7be8)

### Bug Fixes

- **app:** 统一环境准备合同并修复窗口退出崩溃 (#298) (a033be3)
- **desktop:** 修复更新与自启动状态并补齐托盘设置 (#295) (0cfddb6)

### Dependencies

- **toolchain:** 更新兼容依赖并对齐安装执行器 (#302) (4683776)

## 0.8.5

### Bug Fixes

- **runtime:** 修复 UUID 默认环境迁移并更新兼容依赖 (#289) (2f78ceb)

## 0.8.4

### Bug Fixes

- **app:** 修复升级启动与长截图流程 (#287) (90bb23b)

## 0.8.3

### Features

- **ocr:** 随包提供 Paddle 推理并完善截图与环境管理 (#285) (47a9526)

### Bug Fixes

- **bootstrapper:** 按实际依赖检测 .NET Runtime (#283) (15adeab)

## 0.8.2

### Bug Fixes

- **bootstrapper:** 按实际依赖检测 .NET Runtime (#283) (15adeab)

## 0.8.1

### Features

- **ocr:** 退役原生 Paddle 与公式视觉推理入口 (#280) (765a67f)
- **paddle:** 将表格与版面解析迁移到 ONNX Runtime (#279) (ec9ec2b)
- **ocr:** 贯通 Paddle ONNX 三类设备与模型档位 (#276) (6276026)
- **recognition:** 接入 RapidTable 与设备加速并简化截图工具栏 (#269) (eab903b)
- **workbench:** 优化截图编辑与预览并拆分图像转换 (#265) (747f1b6)

### Bug Fixes

- **ci:** 按内容修订校验自动取字并移除重复构建 (#282) (a6b0ae0)
- **runtime:** 固定环境目录并阻止过期发布计划 (#263) (442b466)

### Dependencies

- **web:** 升级 Vite 修复开发服务器安全漏洞 (#266) (10b650c)
- **runtime:** 统一安装器和运行环境依赖版本 (#264) (b3afd9a)

## 0.8.0

### Features

- **editor:** 完善排版输出预设与工具栏定制 (#256) (b42aab9)
- **pins:** 完善贴图编辑与截图历史恢复 (#255) (fe5fee1)
- **editor:** 增加聚光灯、放大镜与水印工具 (#254) (58063dc)
- **project:** 支持可编辑工程保存与恢复 (#253) (bbbcaa7)
- **editor:** 增强遮挡修补与重复内容处理 (7daeadc)
- **capture:** 完善四向长截图与预览纠偏 (#246) (9aa07c7)
- **editor:** 支持系统图片与文本导入为独立对象 (#252) (0f0ccee)
- **ocr:** 为完成画面提供显式识别模式 (#251) (4986a68)
- **editor:** 增加对象多选图层分组与变换 (#249) (4772a4f)
- **editor:** 增强文字序号与说明标注 (#247) (eec926a)
- **editor:** 完善几何标注控制点与工具属性 (#244) (690954f)
- **capture:** 统一截图模式与窗口恢复 (#245) (9052712)
- **editor:** 统一截图工具栏并完善透明度、原图校对与环境路径 (#243) (7dad8a3)

## 0.7.4

### Features

- **workbench:** 完善截图校对与识别结果交互 (#225) (2620462)

## 0.7.3

### Features

- **workbench:** 补齐 Windows 快捷键与主题联动 (#223) (f6a85f5)
- **codes:** 将二维码与条码解码迁入本地宿主 (#219) (fa9d4e1)
- **pdf:** 补齐多文档保存与批量导出 (#211) (6e3f351)
- **pdf:** 添加高清文字层检查与原子校正 (#210) (ed230e3)
- **pdf:** 补齐页面方向处理与插页重排 (#209) (e0fc486)
- **pdf:** 贯通当前文档文字层处理与搜索层保存 (27a2a29)
- **environments:** 增加可恢复的环境与依赖清理 (#206) (566b57c)
- **environments:** 展示真实安装进度与实时日志 (#205) (6fb7648)
- **settings:** 简化运行环境选择与安装确认 (#204) (e72a6af)
- **screenshot:** 增加稳定选区动作与显式识别入口 (#192) (38ecc6c)
- **settings:** 持久化默认识别模式并统一任务继承 (#189) (a4b031f)

### Bug Fixes

- **capture:** 用像素首帧握手收口截图窗口生命周期 (#222) (39a27e3)
- **workbench:** 完善截图交互与 MinerU 文档识别配置 (#203) (9cc72d9)
- **workbench:** 完善截图工具栏并隔离图片会话与启动状态 (#193) (bb78c97)
- **editor:** 统一实时画布与截图输出语义 (#190) (f30b650)

### Performance

- **workbench:** 收口功能归属并限制多窗口状态投递和加载 (#221) (d7934ed)
- **runtime:** 按显式计算需求准备唯一运行环境连接 (#220) (389ca1f)
- **runtime:** 使用随包 uv 统一环境安装执行器 (#218) (f138302)
- **editor:** 按帧合并绘制并清理取消状态 (#191) (028ecdf)

## 0.7.2

### Bug Fixes

- **platform:** 单实例监听器改用专用线程避免线程池饥饿 (#182) (631b0b3)
- **platform:** 消除单实例管道监听的调度竞态 (#181) (0e1719d)
- **runtime:** 消除虚拟环境启动器的进程绑定竞态 (#179) (8fa4433)
- **app:** 统一运行环境设置并修复截图与悬浮工具栏交互 (#178) (e2af2f4)

## 0.7.1

### Features

- **environments:** 提供默认 RapidOCR 环境并拆分模型来源 (#173) (0697bcb)

### Bug Fixes

- **runtime:** 修复安装注册前取消与回执竞态 (#176) (0965fb9)
- **smoke:** 保留工作台启动失败阶段与诊断 (#175) (890df46)
- **e2e:** 使用生产产物隔离网页冷启动 (#174) (c74cb6a)

## 0.7.0

### Features

- **toolbar:** 支持收起时长和自适应主题 (#164) (43fceb3)
- **editor:** 增加本地去水印预览与可撤销修补 (#163) (821b2be)
- **recognition:** 在识别前屏蔽区域并保持贴图取字一致 (9120dba)
- **hotkeys:** 按实键录入并协调原生注册生命周期 (#152) (28d2d22)
- **editor:** 共用截图现场与独立图片编辑 (#159) (7e5baa5)
- **settings:** 合并关于诊断并对齐设置操作 (#154) (3d8338e)
- **settings:** 推荐兼容环境并明确有效下载来源 (#153) (2588cea)
- **codes:** 统一二维码条码生成与图片识别预览 (6e85848)
- **environments:** 复用兼容环境与可信模型缓存 (#149) (455be93)

### Bug Fixes

- **toolbar:** 修复固定工具栏冷启动 XamlRoot 未就绪崩溃 (#170) (580564e)
- **smoke:** 对齐原生环境入口与异步就绪等待 (#166) (e5984c6)
- **shell:** 修复任务栏图标与托盘菜单焦点 (#151) (6b2ac1e)
- **capture:** 统一单击确认与八点缩放手势 (#147) (8acd2db)
- **runtime:** 核对进程实例并稳定心跳验收 (81e26d4)
- **ci:** 校准完整质量入口的运行预算 (55d70aa)
- **runtime:** 修复运行状态与服务重连一致性 (#146) (03e97bd)

### Dependencies

- **toolchain:** 升级正式依赖与 SDK 并适配测试运行器 (#162) (1725b96)

## 0.6.2

### Features

- **capture:** 接入有界纵向长截图与统一图片会话 (#117) (cd73761)
- **paddle:** 贯通多类型识别参数与结构化结果 (6d43c45)
- **environments:** 展示并绑定环境安装来源 (8c5fab4)
- **workbench:** 支持截图原位选字与桌面贴图 (#114) (84d71f2)
- **runtime:** 引入具名虚拟环境与安全切换 (#113) (0afc80c)
- **shell:** 统一原生快捷动作与智能截图入口 (#112) (204da48)
- **capture:** 增加独立截图编辑会话与最终像素识别 (#111) (39dfcf4)

### Bug Fixes

- **desktop:** 核实安装取消终态并排除滚动控制窗污染 (#131) (7980df2)
- **workbench:** 回收 PDF 状态与小窗口布局修复 (#130) (9978bc1)
- **runtime:** 对齐受管理环境启动与探针预算 (#126) (709535d)
- **environment:** 保留环境创建失败的脱敏诊断 (#124) (2714678)

### Dependencies

- **deps:** bump undici from 8.10.0 to 8.11.2 in /src/dotnet/VibeOCR.App/WebAssets (#120) (fbcde89)
- **deps:** 移除未使用的 Python 开发与构建依赖 (#128) (76fec48)

## 0.6.1

### Features

- **qrcode:** 在本地生成二维码并正确编码保存图片 (#101) (fea87ad)
- **mineru:** 支持远程解析并修复工作台资源展示 (#83) (15f7299)

### Bug Fixes

- **runtime:** 保留升级选装意图并修复网页任务请求 (#93) (14d6908)
- **runtime:** 遵循维护失败的权威重试语义 (#84) (d41d975)
- **settings:** 首次进入设置时加载运行环境状态 (#81) (7aba437)
- **batch:** 移除无效并发设置并明确自动调度 (#80) (8ad0924)

## 0.6.0

### Features

- **runtime:** 贯通安装计划确认与独立维护状态 (#75) (ff3c390)

## 0.5.2

### Features

- **screenshot:** 完善截图交互与快捷键状态反馈 (#65) (7860d71)

### Bug Fixes

- **app:** 拆分 T4/T5 里程碑以度量 runtime ensure 阶段 (#67) (3d58ed9)
- **app:** 修复 Supervisor 启动期间识别命令未等待即失败 (#66) (83a2683)

## 0.5.1

内部改进与维护。

## 0.5.0

### Features

- **app:** 桌面悬浮工具栏与贴边隐藏 (#62) (484af48)

### Bug Fixes

- **app:** 修复高 DPI 窗口几何与工作台高度链自适应 (#61) (c407a1e)
- **platform:** 修复便携布局注册与安装器声明失配 (#60) (ad3fb4e)

## 0.4.3

### Features

- **update:** 支持相邻版本 Velopack 增量更新 (#55) (9134fb0)

### Bug Fixes

- **app:** 修复启动依赖并完善截图标注 (#57) (1f34482)

## 0.4.2

### Dependencies

- **toolchain:** 更新 SDK 与应用依赖 (#53) (2a68c1b)

## 0.4.1

### Features

- **recognition:** 落地正式识别模式契约 (#51) (bc4f27f)

### Bug Fixes

- **runtime:** 修复首启安装范围与提交取消 (#50) (2b72411)

## 0.4.0

### Features

- **release:** Portable 成为唯一用户资产并保留 Velopack feed (#41) (c12fc19)
- **portable:** 切换完全便携状态根并收口可变路径 (#40) (e9dba1a)
- **app:** 实现运行时维护操作编排与回显 (#39) (29e74b7)
- **app:** 实现 OCR 引擎、功能与下载源选择界面 (#38) (67112ea)
- **platform:** 新增运行时选择服务与引擎偏好迁移 (#37) (d188bd2)
- **protocol:** 升级 Protocol SDK 至 2.7.1 并接入选择契约 (#36) (102fef0)

### Bug Fixes

- **release:** 规范便携包文件名 (#48) (3acdbba)
- **settings:** 恢复模型源选择 (#47) (587f8b8)
- **release:** 收敛基础运行时产品闭包 (#46) (c67026c)
- **next:** 收敛 Portable 路径与维护协调契约 (#43) (0f7422d)
- **bootstrapper:** 启动失败写入用户日志 (#34) (8c20973)

## 0.3.1

### Features

- **updater:** 迁移 Velopack 更新链 (#27) (15dc590)
- **product:** 完成 VibeOCR 产品化基线 (#25) (e24a267)

### Bug Fixes

- **settings:** 原子写入桌面配置 (#30) (d09b9b8)
- **automation:** 避免污染 scripts 命名空间 (#29) (a027e0e)
- **update:** 修复更新代理回退 (aea7bd1)

### Dependencies

- **protocol:** 升级 .NET Protocol SDK 至 2.5.0 (#31) (435898d)

## 0.3.0

### Features

- **workbench:** 迁移统一 Web 工作台与原生深宿主 (#18) (6d70f2b)
- **runtime:** 接入可靠维护与组件修复 (#14) (e2648eb)

### Bug Fixes

- **platform:** 吸收 supervisor 启动期后代 (afc885f)
- **release:** 修复 supervisor 退出竞态并恢复 0.3.0 发版 (35a0668)
- **protocol:** 解耦 SDK 与运行时协商 (#16) (272c009)
- **ci:** 修复镜像标签同步并完善六仓治理 (#15) (ad38f01)

## 0.2.0

### Features

- **runtime:** 展示安装进度与 Backend 依赖状态 (#12) (7d49a66)
- **runtime:** 接入统一 Runtime Host 契约 (#5) (16c04ad)
- **ci:** 统一 CI/CD 自动化 (#6) (4cd832a)
- publish VibeOCR Next 0.1.0 preview (3b3328b)

### Bug Fixes

- **release:** 统一候选派生资产归属 (#10) (cfb0ca8)
- **ci:** 修复发布 tag 推送认证 (#9) (6b3ba9e)
- align startup benchmark arguments (a4158c8)
- complete standalone Next release tooling (c6e0fb0)
- lock published protocol packages (41bdebb)
- compare component locks semantically (d2a31af)

### Performance

- **ci:** 支持统一分片门禁与取消过时 PR 运行 (#11) (436d066)

All notable changes to this project will be documented in this file. The format
is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this
project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
