# PDF 批处理性能抽测

本次在 Windows 本机回环 HTTP 和随包 PP-OCRv6 small CPU 模型上分段计时。样本为 8 页 Letter PDF，模拟扫描页与原生文字页交替。扫描页用固定种子 17 生成灰底，绘制 14 行票据文字，再按 JPEG 质量 80 嵌入；文字页含 20 行。两类页面均以 300 DPI 渲染为 2550 × 3300 像素。

| 耗时范围 | 对照 | 结果（热测中位数） |
| --- | --- | --- |
| 单张扫描页，从发出渲染请求到收齐 PNG | 旧响应 / 完整字节响应 | 381.8 / 124.1 ms |
| 单张原生文字页，同上 | 旧响应 / 完整字节响应 | 256.6 / 100.0 ms |
| CPU 模型处理相同 8 页图像 | 每批 4 页 / 每批 8 页 | 39.3 / 49.3 s |
| 将文字层写入打开的 8 页文档，4 页写入、4 页跳过，未保存到磁盘 | 两次 4 页请求 / 一次 8 页请求 | 20.4 / 15.1 ms |
| 通过 Supervisor 提交 4 页 PNG（共 2,479,446 字节） | multipart 解析、校验、暂存及创建任务 | 39.9 ms |

渲染计时包含光栅化、编码和响应交付。每页先预热一次，再测三次，并将返回图片解码为 RGB 与原始渲染逐字节核对。旧实现用按行迭代的文件对象传递已经编码完成的 PNG，扫描页的 940,221 字节分成 905 段，文字页的 304,247 字节分成 585 段。新实现直接返回字节，响应包含准确的 Content-Length。

模型测试预先渲染相同的八张输入，按 4、8、8、4、4、8、8、4 交替分批，丢弃各自首次用时。4 页组的三个样本为 39.3、38.5、44.4 秒，8 页组为 49.3、50.9、46.2 秒。逐页核对的 136 个文字块内容和坐标一致。整批 8 页含 67,320,000 像素，超出桌面任务 64,000,000 像素预算，故仅在模型层做对照。冷模型初始化另耗时约 54 秒。

对同一张扫描页，PNG 压缩级别 1、3、6 的编码中位数分别为 60、70、81 ms，输出分别为 1,588,349、976,644、940,221 字节。产品继续使用已有编码参数和批次预算。本次数字不能直接换算成 GUI 整本完成时间，预取会使部分耗时重叠。针对构建后的产品，仓库已有端到端入口，可分别测 CPU、DirectML、冷启动、热启动及前台翻页，例如：

```powershell
./scripts/t3_pdf_pipeline.ps1 -ProductRoot <构建后的产品目录> -Kinds scan_short,mixed -Runs 3 -Provider cpu
```

Starlette 的 Response 接受字节并设置 Content-Length，适合已在内存中编码完成的页面。PyMuPDF 建议用独立进程处理并行页面，避免多线程同时操作文档。PaddleOCR 的基准工具区分预热与正式采样，也支持分阶段计时。[Starlette 响应](https://starlette.dev/responses/) · [PyMuPDF 并行处理](https://pymupdf.readthedocs.io/en/latest/recipes-multiprocessing.html) · [PaddleOCR 性能测试](https://www.paddleocr.ai/latest/en/version3.x/inference_deployment/others/benchmark.html)
