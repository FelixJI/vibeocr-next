# 小 PR 集中合并时的 CI 吞吐量调研

2026-12-04，实测基线取自下述快照，首批已确认范围和回放结果见后文。配置取自调查时的 `main`，提交为 `c1b1dfb8`。[仓库快照](https://github.com/FelixJI/vibeocr-next/tree/c1b1dfb89797541d52d19d8b1962acbb0d999c51)

## 结论

建议把 CI 改为按改动影响和交付时点分层。17 个样本中有 16 个在同步 `main` 后再次通过 CI，说明重复执行确实存在。另一个决定成本的因素是每次执行的内容：单次 `Verify repository` 的中位数为 38.5 分钟，甚至只调整 Playwright 用例时也会打包整个 Windows 产品。优先解决哪些检查必须在哪一步通过，保留小 PR 的独立审阅、发布说明和回退能力。[#399 的改动](https://github.com/FelixJI/vibeocr-next/pull/399/files) · [#402 的提交历史](https://github.com/FelixJI/vibeocr-next/pull/402/commits)

## 实测基线

按连续 PR 编号固定样本，合并发生在北京时间 12 月 3 日 23:25 至 12 月 4 日 16:35。逐一核对 PR 分支、提交父节点、合并提交和 Actions run。已关闭 PR 的 17 次 skipped 事件单独剔除。以下计数按 run ID，重新执行同一 run 仍计一次。耗时是墙钟时间，分位数取最近秩。[Actions 运行记录](https://github.com/FelixJI/vibeocr-next/actions/workflows/ci.yml)

| 指标 | 结果 |
| --- | --- |
| 改动规模 | 17 个 PR 的文件数中位数为 2，15 个最多改 3 个文件 |
| PR 侧的 CI 次数 | 36 次，34 次最终成功、2 次取消，相当于每个合入 PR 2.12 次 |
| 成功运行的触发提交 | 17 次对应业务或测试提交，另 17 次对应同步主线的合并提交，分布在 16 个 PR |
| 最终 head 成功 run 从创建到结束 | 中位数 50.0 分钟，P90 为 79.2 分钟，含两次 run 的重试等待 |
| 最终成功作业中的 `Verify repository` | 17 个样本的中位数 38.5 分钟 |
| 作业启动前的等待 | 仅计最终 head 一次完成的 15 个样本。从 run 创建到 plan 开始，加上 plan 完成到 required 开始，中位数 8.9 分钟，P90 为 29.8 分钟。其间包含 GitHub 调度与作业交接 |

#402 展示了这个循环。其初始提交通过 CI，#401 合入后同步 `main`，最终 head 的 CI 再用 46.6 分钟才结束。#399 只有一次成功的 PR 运行。两个样本的差异说明，已经开了 PR 并完成首轮 CI 后，仅调整同步次序，仍会付出首轮成本。[#402 首轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47054273002) · [#402 最终一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47292063681) · [#399 唯一一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47051857787)

### 单次耗时来自哪里

仓库已启用同一 PR 的旧 run 取消；`closed` 用于停止尚在运行的旧任务。GitHub 的 `main` 规则要求分支同步并通过 `required`。CI 模板支持分片，当前项目没有声明 `ci_shards`，实际运行走 Windows `plan` 和单个 `required`，后者依次执行 bootstrap、quality、E2E、完整打包和 smoke。合并后的 `main` CI 另行验证 squash 结果并上传候选。CD 按触发的 run ID 下载对应 source SHA 的候选。[分支规则](https://github.com/FelixJI/vibeocr-next/rules?ref=refs%2Fheads%2Fmain) · [CI](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/.github/workflows/ci.yml) · [项目门禁](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/.ci/project.json) · [编排实现](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/scripts/automation_ci.py#L211-L252) · [CD 交接](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/.github/workflows/cd.yml#L43-L82)

下表根据作业日志中的命令起止标记计算，单位为分钟。Web 视觉测试已包含在 quality 中。这三个成功作业用于辨认阶段开销；总体分位数见上表。

| 成功运行 | quality | 其中 Web 视觉测试含构建 | E2E | release build | release smoke |
| --- | ---: | ---: | ---: | ---: | ---: |
| [#400 最终一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47272386565/job/144838816030) | 13.1 | 8.0 | 4.5 | 8.3 | 0.9 |
| [#402 最终一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47292063681/job/144903129754) | 18.4 | 9.8 | 6.0 | 14.3 | 1.4 |
| [#398 首轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47051761572/job/144089944071) | 17.2 | 9.5 | 5.7 | 12.4 | 1.2 |

## 已确认的 PR 打包范围

目标为 `main` 的普通 PR 始终执行项目声明的完整 `bootstrap`、`quality` 和 `e2e`。只有下表的改动可以将 `release_build` 和 `release_smoke` 延后至合并后的 `main`。分类器比较事件 base 与实际测试合并提交的 Git 树，同时验证 checkout 和两个父提交。PR 可在同一类内修改已列出的对应测试。

| 类别 | 可延后打包的改动 |
| --- | --- |
| Web E2E | 仅修改 WebAssets 的 `e2e/` 直属既有普通 `*.spec.ts` 用例 |
| Python 导出和文本投影 | HTML 内嵌、Office 正文映射、缺图统计、正文投影、HTML 提取纯文本的登记函数。按函数、导入和调用的变化判断 |
| Runtime 兼容码渲染 | `QrcodeService._generate_qr` 和 `_generate_barcode` 中的渲染。字体、外部资源和桌面解码仍走全量 |
| Platform 旧配置解码 | `ProfileMigrationClient` 中读取既有文件和处理字符解码的语句。路径、schema、备份与写回走全量 |
| 新增纯 Python 导出辅助模块 | 在 `documents/utils/` 直属目录新增满足规则的标准库模块，由登记的导出代码导入和调用，同时修改导出回归套件。PR 另跑 `export_wheel`，构建并安装本次 Runtime wheel，从隔离的安装目录导入每个新增模块并运行导出回归 |

删除、重命名、模式变化、跨类别混改、未知路径及无法解析的差异走完整产品构建与 smoke。发布 PR 和 `main` push 也走全量。每次 `main` push 仍负责生成自己的候选，CD 消费同一运行的候选。将 `.ci/project.json` 中的 `defer_low_risk_pr_packaging` 设为 `false` 可恢复所有 PR 全量。

### #386–#403 的实际回放

使用工作流调用的 `scripts.pr_packaging_scope.classify_changes`，输入每个 squash 提交及其第一父提交。按 PR 编号取样，包含较早合入的 #399。[样本截止提交](https://github.com/FelixJI/vibeocr-next/tree/7725f81837ec95f47c71123e93f6c2eb8e3bd680)

| 分类器结果 | 实际 PR | 数量 |
| --- | --- | ---: |
| 导出，额外验证已安装 wheel | #386 | 1 |
| 导出和文本投影 | #393、#396、#398、#400 | 4 |
| 兼容码渲染 | #388、#391 | 2 |
| 旧配置解码 | #389 | 1 |
| 既有 Web E2E 用例 | #399 | 1 |
| 完整打包 | #387、#390、#392、#394、#395、#397、#401、#402、#403 | 9 |

命中 **9/18（50.0%）**。#392 同时修改 HTTP host，#403 同时修改 Playwright 配置，两者都走全量。#389 和 #393 曾在合入前的首次 attempt 因 `app-tests` 失败，这项门禁仍在 E2E 内执行。[#392 文件差异](https://github.com/FelixJI/vibeocr-next/pull/392/files) · [#403 文件差异](https://github.com/FelixJI/vibeocr-next/pull/403/files) · [#389 首次失败](https://github.com/FelixJI/vibeocr-next/actions/runs/47195394906/job/144572651852) · [#393 首次失败](https://github.com/FelixJI/vibeocr-next/actions/runs/47232146909/job/144709237297)

9 个命中 PR 的最后一轮成功作业共花 **117.6 分钟**执行完整打包和 smoke。计入这些 PR 的较早成功运行，共 17 轮、**215.4 分钟**。这是 PR 侧可省去的 Windows runner 毛用时，未扣 #386 新增的 wheel 验证，也未计排队或合并后的运行。[#386 最后一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47166040045/job/144477036203) · [#399 最后一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47051857787/job/144066625900) · [#400 最后一轮](https://github.com/FelixJI/vibeocr-next/actions/runs/47272386565/job/144838816030)

用 #386 的历史源码和对应测试实际构建、离线安装 Runtime wheel，从安装目录执行了 `html_images` 中的函数，70 个导出用例通过。最终一轮本机热缓存共 8.59 秒，含构建、安装和测试。对照运行保留源码，只把该模块排除在 wheel 外，隔离导入按预期以退出码 1 失败。再加入能正确安装、测试未调用的第二个模块，70 个导出用例仍通过，wheel 门禁指出未被执行的模块并以退出码 1 失败。

在仓库根目录使用 PowerShell 可复现这批分类：

```powershell
@'
import re
import subprocess
from pathlib import Path
from scripts.pr_packaging_scope import classify_changes

rows = subprocess.check_output(
    ["git", "log", "-60", "--first-parent", "--format=%H %P %s", "7725f818"],
    text=True, encoding="utf-8",
)
for row in rows.splitlines():
    tree, base, title = row.split(" ", 2)
    pr = re.search(r"\(#(\d+)\)$", title)
    if pr and 386 <= int(pr[1]) <= 403:
        plan = classify_changes(Path.cwd(), base, tree)
        print(pr[1], tree[:8], plan or "full")
'@ | uv run --frozen python -
```

## 其他选项

- **GitHub 原生 Merge Queue。** 仓库 API 显示 owner 类型为 `User`、仓库为 public。GitHub 当前把原生队列提供给组织名下的公开仓，以及满足 Enterprise Cloud 条件的组织私仓。若将来迁移组织，还须增加 `merge_group` 的门禁与事件校验，并继续限定正式候选只来自 main push。GitHub 的 merge limits 控制几项通过后一起落入主线，每个 merge group 仍各自运行检查。[仓库元数据](https://api.github.com/repos/FelixJI/vibeocr-next) · [GitHub Merge Queue 文档](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/configuring-pull-request-merges/managing-a-merge-queue)
- **优化单轮 CI。** 如果试点后单轮仍是主要限制，优先测 Web 视觉测试内最耗时的用例，以及打包阶段再次执行的 `npm ci` 和生产构建。质量门已经验证视觉测试构建的 `dist`。若实测重复构建占比值得消除，可让打包在同一次 CI、同一 checkout 中显式接收这份已验证的产物，保留独立打包的默认构建、缺失产物失败和实际发布目录上的 WebView smoke。对照阶段耗时、完整 `required` 和 Windows 作业总分钟，并验证干净构建与候选 smoke，再决定推广。公共自动化深模块有三仓同步要求，项目专属改动优先落在本仓脚本。简单打开已有 shard 仍会先串行执行 quality、E2E 和 build；三个日志中的 MinerU 合同本身也仅需约 36–41 秒。[质量入口](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/scripts/check_quality.py#L111-L125) · [打包入口](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/scripts/build-release.ps1#L50-L81) · [分片准备阶段](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/scripts/automation_ci.py#L97-L117)
- **路径分流和增加 runner。** 典型样本包含 Python Runtime、小型 C# 修复及 Web 测试，调研基线对这些 PR 均执行了真实打包和 smoke。按目录只跑一层会改变验收契约；在必需 workflow 顶层加路径过滤还可能令检查一直 pending。增加 runner 容量可以缓解排队，但每次提交的实际工作量与严格同步引起的重跑仍存在。本次数据只能量出等待，不能据此确定账户配额或付费扩容收益。[仓库 CI 规则](https://github.com/FelixJI/vibeocr-next/blob/c1b1dfb89797541d52d19d8b1962acbb0d999c51/AGENTS.md) · [GitHub 状态检查说明](https://docs.github.com/en/pull-requests/how-tos/merge-and-close-pull-requests/troubleshooting-required-status-checks)
