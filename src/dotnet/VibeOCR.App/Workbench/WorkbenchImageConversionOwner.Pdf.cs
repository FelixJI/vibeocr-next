using System.Text.Json;
using VibeOCR.App.Features.Configuration;
using VibeOCR.Platform.Inference;

namespace VibeOCR.App.Workbench;

public sealed record ImagePdfExportState(long Generation, string Phase, string? Message = null);

internal sealed partial class WorkbenchImageConversionOwner
{
  private sealed record PdfRequest(string[] Paths, CancellationTokenSource Cancellation)
  {
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  private PdfRequest? pdfRequest;
  private ImagePdfExportState pdfExport = new(0, "idle");
  internal ImagePdfExportState PdfExport { get { lock (gate) return pdfExport; } }

  private async Task<ImageConversionWorkbenchState> ExportPdfAsync(CreateImagePdfCommand create, CancellationToken token)
  {
    // 在 UI 线程取得现有 PDF 客户端；合成不打开工作台文档，也不改变其保存目标。
    IInferenceClient client = pdfClient();
    Task exporting = CreatePdfAsync(create.Generation, create.QueueRevision, create.ItemCount, pickExportFolder,
      async (paths, output, ct) =>
      {
        var health = await client.GetHealthAsync(ct);
        if (!health.Capabilities.Contains(VibeOCR.Runtime.Contracts.Generated.RuntimeProtocol.PDF_IMAGE_MERGE_V1))
          throw new NotSupportedException();
        await client.WriteImagePdfAsync(paths, output, ct);
      }, token);
    operations.Publish(CurrentState());
    await exporting;
    return CurrentState();
  }

  // 只有刚看到这轮状态的操作才能启动下一轮。文件路径只来自当前桌面队列。
  internal Task CreatePdfAsync(long generation, long revision, int count, Func<Task<string?>> pickFolder,
    Func<IReadOnlyList<string>, Stream, CancellationToken, Task> writePdf, CancellationToken token)
  {
    PdfRequest request;
    lock (gate)
    {
      token.ThrowIfCancellationRequested();
      if (!routeActive || pdfRequest is not null || batch is not null || generation != pdfExport.Generation ||
        revision != queueRevision || count != items.Count || count is < 1 or > 512)
        throw new RetiredException();
      pdfRequest = request = new(items.Select(file => file.Path).ToArray(), CancellationTokenSource.CreateLinkedTokenSource(token));
      pdfExport = new(generation + 1, "running", $"正在准备合并 {count} 张图片。");
    }
    return CreatePdfCoreAsync(request, pickFolder, writePdf);
  }

  internal void CancelPdfExport(long generation)
  {
    lock (gate)
    {
      if (generation == pdfExport.Generation) CancelPdf();
    }
  }

  // 调用方持有 gate。提交和取消共用同一把锁，已移入目标的文件不再标成取消。
  private void CancelPdf()
  {
    if (pdfRequest is not { } request || pdfExport.Phase != "running") return;
    pdfExport = new(pdfExport.Generation, "cancelling", "正在取消合并…");
    request.Cancellation.Cancel();
  }

  private async Task CreatePdfCoreAsync(PdfRequest request, Func<Task<string?>> pickFolder,
    Func<IReadOnlyList<string>, Stream, CancellationToken, Task> writePdf)
  {
    CancellationToken token = request.Cancellation.Token;
    string? failure = "没有生成 PDF，合并未完成。";
    try
    {
      string? directory = await pickFolder().WaitAsync(token);
      if (directory is null)
      {
        failure = null;
        return;
      }
      token.ThrowIfCancellationRequested();
      if (ensureRuntimeReady is not null) await ensureRuntimeReady(token);
      await Task.Run(() => EditorPreferencesStore.WriteNewAsync(directory, "合并图片.pdf", token,
        async (temporary, ct) =>
        {
          await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
          await writePdf(request.Paths, output, ct);
        },
        async (temporary, candidate) =>
        {
          if (BeforeExportCommit is { } beforeCommit) await beforeCommit(temporary);
          lock (gate)
          {
            token.ThrowIfCancellationRequested();
            File.Move(temporary, candidate, overwrite: false);
            pdfExport = new(pdfExport.Generation, "saved", $"已将 {request.Paths.Length} 张图片合并为 {Path.GetFileName(candidate)}。");
          }
        }), token);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (InferenceClientException error) { failure = ImagePdfError(error, request.Paths.Length); }
    catch (NotSupportedException) { failure = "当前 Runtime 不支持图片合成 PDF。"; }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
    {
      failure = "没有生成 PDF，请检查输出目录和可用空间。";
    }
    catch (Exception error) when (error is InvalidOperationException or System.Net.Http.HttpRequestException or OperationCanceledException or InvalidDataException or JsonException)
    {
      failure = "本地 PDF 服务未完成合并，请检查运行状态后重试。";
    }
    finally
    {
      lock (gate)
      {
        if (pdfExport.Phase != "saved")
          pdfExport = failure is null || token.IsCancellationRequested
            ? new(pdfExport.Generation, "cancelled", "已取消合并，未生成 PDF。")
            : new(pdfExport.Generation, "failed", failure);
        pdfRequest = null;
        request.Cancellation.Dispose();
        request.Finished.TrySetResult();
      }
    }
  }

  private static string ImagePdfError(InferenceClientException error, int count)
  {
    // 只投影已知错误和经过校验的页号，避免把路径或底层异常送到 Web。
    const string failed = "未能合并图片，请检查文件和本地 PDF 服务。";
    if (error.ReasonCode == "image_pdf_busy") return "上一份 PDF 仍在处理中，请稍后再合并。";
    if (!error.Detail.TryGetValue("position", out JsonElement item) || item.ValueKind != JsonValueKind.Number ||
      !item.TryGetInt32(out int number) || number < 1 || number > count)
      return error.ReasonCode == "image_pdf_size" ? "生成的 PDF 超过 128 MiB，请分批合并。" : failed;
    return error.ReasonCode switch
    {
      "image_pdf_missing" => $"找不到第 {number} 张图片，请重新添加。",
      "image_pdf_frames" => $"第 {number} 张图片包含多帧，请换用静态图片。",
      "image_pdf_limit" => $"第 {number} 张图片超过单张限制，请先缩小或压缩图片。",
      "image_pdf_pixels" => $"合并到第 {number} 张时超过 1.28 亿像素，请分批合并。",
      "image_pdf_size" => $"合并到第 {number} 张时超过 128 MiB，请分批合并。",
      "image_pdf_decode" => $"第 {number} 张图片无法读取，请检查格式或文件是否损坏。",
      _ => failed,
    };
  }
}
