using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using VibeOCR.App.Features.Configuration;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace VibeOCR.App.Workbench;

internal static class WorkbenchImageConversionCodec
{
  internal sealed class DecodeUnavailableException(Exception error) : InvalidOperationException(
    "格式解码不可用或图片内容损坏。", error);

  private const long MaximumImageBytes = 64 * 1024 * 1024;
  private const int MaximumInputSide = 32768;
  private const int MaximumInputPixels = 64_000_000;

  internal static async Task EncodeAsync(string path, string temporary, ImageOutputPreset preset, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    bool jpeg = preset.Format == "image/jpeg";
    (uint width, uint height, uint outputWidth, uint outputHeight, byte[] pixels) = await DecodeAsync(path, preset, token);
    if (jpeg) CompositeOnWhite(pixels, token);

    await using FileStream file = new(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous);
    using var output = file.AsRandomAccessStream();
    BitmapEncoder encoder = jpeg
      ? await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, JpegOptions(preset.Quality))
      : await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
    token.ThrowIfCancellationRequested();
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, jpeg ? BitmapAlphaMode.Ignore : BitmapAlphaMode.Straight,
      width, height, 96, 96, pixels);
    if (outputWidth != width || outputHeight != height)
    {
      encoder.BitmapTransform.ScaledWidth = outputWidth;
      encoder.BitmapTransform.ScaledHeight = outputHeight;
      encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
    }
    await encoder.FlushAsync();
    token.ThrowIfCancellationRequested();
    if (output.Size is 0 or > MaximumImageBytes) throw new InvalidDataException("图片编码为空或超过 64MiB 上限。");
  }

  private static async Task<(uint Width, uint Height, uint OutputWidth, uint OutputHeight, byte[] Pixels)> DecodeAsync(
    string path, ImageOutputPreset preset, CancellationToken token)
  {
    using FileStream input = File.OpenRead(path);
    if (input.Length is < 1 or > MaximumImageBytes) throw new InvalidDataException("图片超过 64MiB 上限。");
    using var source = input.AsRandomAccessStream();
    try
    {
      // BitmapDecoder 自身暴露首帧。保留旧静态转码的颜色语义，且不复制输入元数据。
      BitmapDecoder decoder = await BitmapDecoder.CreateAsync(source);
      token.ThrowIfCancellationRequested();
      uint width = decoder.OrientedPixelWidth, height = decoder.OrientedPixelHeight;
      if (width is 0 or > MaximumInputSide || height is 0 or > MaximumInputSide ||
        (long)width * height > MaximumInputPixels)
        throw new InvalidDataException("图片超过 64MP 或单边 32768 上限。");
      uint outputWidth = preset.Width == 0 ? width : (uint)preset.Width;
      uint outputHeight = preset.Height == 0 ? height : (uint)preset.Height;
      if (outputWidth is 0 or > VibpProjectLimits.MaximumResizeSide ||
        outputHeight is 0 or > VibpProjectLimits.MaximumResizeSide ||
        (long)outputWidth * outputHeight > VibpProjectLimits.MaximumResizePixels)
        throw new InvalidDataException("输出图片超过 64MP 或单边 16384 上限。");
      var transform = new BitmapTransform();
      Guid codec = decoder.DecoderInformation.CodecId;
      bool shrink = outputWidth <= width && outputHeight <= height && (outputWidth < width || outputHeight < height);
      if (shrink && decoder.BitmapAlphaMode == BitmapAlphaMode.Ignore &&
        decoder.PixelWidth == width && decoder.PixelHeight == height &&
        (codec == BitmapDecoder.BmpDecoderId || (codec == BitmapDecoder.PngDecoderId && await HasDefaultOrientationAsync(decoder))))
      {
        transform.ScaledWidth = outputWidth;
        transform.ScaledHeight = outputHeight;
        transform.InterpolationMode = BitmapInterpolationMode.Linear;
        width = outputWidth;
        height = outputHeight;
      }
      // 原生操作真正结束后才释放工作槽，取消不会让两个像素缓冲并行存活。
      token.ThrowIfCancellationRequested();
      PixelDataProvider decoded = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
        transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
      token.ThrowIfCancellationRequested();
      return (width, height, outputWidth, outputHeight, decoded.DetachPixelData());
    }
    catch (Exception error) when (error is COMException or NotSupportedException)
    {
      throw new DecodeUnavailableException(error);
    }
  }

  private static async Task<bool> HasDefaultOrientationAsync(BitmapDecoder decoder)
  {
    const string orientation = "System.Photo.Orientation";
    try
    {
      var properties = await decoder.BitmapProperties.GetPropertiesAsync((string[])[orientation]);
      return !properties.TryGetValue(orientation, out BitmapTypedValue? value) || value.Value is (ushort)1;
    }
    catch (Exception error) when (error is COMException or NotSupportedException)
    {
      // 元数据读取不可用时沿用完整解码、再编码缩放的路径。
      return false;
    }
  }

  private static BitmapPropertySet JpegOptions(double quality)
  {
    int percent = (int)Math.Round(quality * 100, MidpointRounding.AwayFromZero);
    var subsampling = percent == 100 ? JpegSubsamplingMode.Y4Cb4Cr4 : JpegSubsamplingMode.Y4Cb2Cr0;
    return new BitmapPropertySet
    {
      ["ImageQuality"] = new BitmapTypedValue(percent / 100f, PropertyType.Single),
      ["JpegYCrCbSubsampling"] = new BitmapTypedValue((byte)subsampling, PropertyType.UInt8),
    };
  }

  private static void CompositeOnWhite(byte[] pixels, CancellationToken token)
  {
    for (int index = 0; index < pixels.Length; index += 4)
    {
      if ((index & 0xfffff) == 0) token.ThrowIfCancellationRequested();
      int alpha = pixels[index + 3];
      if (alpha == 255) continue;
      for (int channel = 0; channel < 3; channel++)
        pixels[index + channel] = (byte)(255 - ((255 - pixels[index + channel]) * alpha + 127) / 255);
      pixels[index + 3] = 255;
    }
  }
}
