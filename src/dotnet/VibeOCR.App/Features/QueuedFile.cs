namespace VibeOCR.App.Features;

internal enum QueuedFileKind { Image, Pdf, Office, Unsupported }

/// <summary>批量识别与图像转换共享输入格式及路径去重。队列、识别状态和导出各自持有。</summary>
internal sealed class QueuedFile(string path)
{
  private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
  {
    [".png"] = "image/png",
    [".jpg"] = "image/jpeg",
    [".jpeg"] = "image/jpeg",
    [".bmp"] = "image/bmp",
    [".gif"] = "image/gif",
    [".tif"] = "image/tiff",
    [".tiff"] = "image/tiff",
    [".webp"] = "image/webp",
    [".jp2"] = "image/jp2",
    [".pdf"] = "application/pdf",
    [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
  };

  internal static IReadOnlyList<string> Extensions { get; } = MediaTypes.Keys.ToArray();
  internal static IReadOnlyList<string> ImageExtensions { get; } =
    MediaTypes.Where(pair => pair.Value.StartsWith("image/", StringComparison.Ordinal))
      .Select(pair => pair.Key).ToArray();

  internal static string MediaType(string extension) =>
    MediaTypes.TryGetValue(extension, out string? type) ? type :
      throw new InvalidDataException($"Unsupported batch input format: {extension}");

  internal Guid Id { get; } = Guid.NewGuid();
  internal string Path { get; } = System.IO.Path.GetFullPath(path);
  internal string Name { get; } = System.IO.Path.GetFileName(path);
  internal QueuedFileKind Kind { get; } = Classify(System.IO.Path.GetExtension(path));

  // 保留文件末尾的批次编号和扩展名，截断时不拆开代理对。
  internal static string DisplayName(string name, int maximum = 64)
  {
    if (name.Length <= maximum) return name;
    int prefix = maximum - 23;
    int suffix = name.Length - 22;
    if (char.IsHighSurrogate(name[prefix - 1])) prefix--;
    if (char.IsLowSurrogate(name[suffix])) suffix++;
    return string.Concat(name.AsSpan(0, prefix), "…", name.AsSpan(suffix));
  }

  private static QueuedFileKind Classify(string extension) => MediaTypes.GetValueOrDefault(extension) switch
  {
    null => QueuedFileKind.Unsupported,
    "application/pdf" => QueuedFileKind.Pdf,
    string mime when mime.StartsWith("image/", StringComparison.Ordinal) => QueuedFileKind.Image,
    _ => QueuedFileKind.Office,
  };

  internal static QueuedFile[] NewFiles(IEnumerable<string> paths, IEnumerable<string> existing)
  {
    // 全部路径规范化成功后再修改队列，避免某个坏路径让前面的文件留在未发布的状态。
    var known = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
    return paths.Select(path => new QueuedFile(path)).Where(file => known.Add(file.Path)).ToArray();
  }
}
