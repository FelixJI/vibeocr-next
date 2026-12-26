using VibeOCR.App.Features.Pins;
using VibeOCR.App.Features.Recognition;
using Xunit;

namespace VibeOCR.App.Tests;

/// <summary>#514 “钉住所选”预检：无选区/纯空白/超容量在建窗前拒绝，不截断也不退回全文。</summary>
public sealed class PinnedSelectionPinTests
{
  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData(" \t\r\n")]
  [InlineData("\u3000\u3000")]
  public void MissingOrWhitespaceSelectionIsRefusedWithoutPin(string? text) =>
      Assert.Equal("请先在图片上选中文字", PinnedImageWindow.SelectionPinFailure(text));

  [Fact]
  public void OverCapacitySelectionIsRefusedInsteadOfTruncated()
  {
    string text = new('字', PinSnapshotStore.MaximumRecoveryCharacters);
    Assert.Null(PinnedImageWindow.SelectionPinFailure(text));
    Assert.NotNull(PinnedImageWindow.SelectionPinFailure(text + "末"));
  }

  [Theory]
  [InlineData("运单 WB2024123456\n收件人 张三")]
  [InlineData("a")]
  public void SelectionWithinCapacityIsAccepted(string text) =>
      Assert.Null(PinnedImageWindow.SelectionPinFailure(text));
}
