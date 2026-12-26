using System.Text.Json;
using VibeOCR.App.Workbench;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class ScreenshotReadingOrderTests
{
  private static JsonElement Block(string text, double left, double top,
    double height = 40, int? order = null) =>
    JsonSerializer.SerializeToElement(new
    {
      text, bbox = new[] { left, top, left + 150, top + height }, order, score = 0.87,
    });

  private static IReadOnlyList<RecognitionTextLayerLine> Project(params JsonElement[] blocks)
  {
    var lines = WorkbenchImageOwner.ProjectTextLayerLines(blocks, out string? error, out _);
    Assert.Null(error);
    Assert.NotNull(lines);
    return lines;
  }

  [Fact]
  public void SameRowCopiesFieldsLeftToRightWithoutChangingOriginalMetadata()
  {
    JsonElement[] items =
    [
      Block("168.50", 640, 110, order: -1),
      Block("007", 40, 112.5, order: 3),
      Block("件", 330, 111),
      Block("件", 330, 160),
      Block("008", 40, 165),
      Block("06.00", 640, 162),
    ];
    var lines = Project(items);
    Assert.Equal((string[])["007", "件", "168.50", "008", "件", "06.00"], lines.Select(line => line.Text));
    Assert.Equal(new RecognitionTextLayerLine("007", 40, 112.5, 190, 152.5, 3, 0.87), lines[0]);
    Assert.Null(lines[2].Order);
    Assert.Equal(lines, Project([.. items.Reverse()]));
  }

  [Fact]
  public void CompleteEngineOrderStillTakesPriorityOverRowsAndColumns()
  {
    var lines = Project(Block("甲", 40, 100, order: 2), Block("乙", 520, 102, order: 1),
      Block("丙", 40, 160, order: 0));
    Assert.Equal((string[])["丙", "乙", "甲"], lines.Select(line => line.Text));
  }

  [Fact]
  public void AdjacentRowsAreNotJoinedThroughAnIndentOrASpanningBox()
  {
    var lines = Project(
      Block("上", 500, 100), Block("缩进", 80, 136),
      Block("跨两行", 500, 220, height: 110), Block("第一行", 80, 222), Block("第二行", 80, 280),
      Block("带边注", 500, 350), Block("边注", 470, 355));
    Assert.Equal((string[])["上", "缩进", "跨两行", "第一行", "第二行", "带边注", "边注"],
      lines.Select(line => line.Text));
  }

  [Theory]
  [InlineData(79, 139, 40)]
  [InlineData(58, 141, 17)]
  [InlineData(55, 139, 15)]
  public void ABoxCoveringTwoTightlySpacedLinesCannotSeparateThem(double height, double top, double secondHeight)
  {
    var lines = Project(Block("跨两行", 500, 100, height), Block("第一行", 80, 101),
      Block("第二行", 80, top, secondHeight));
    Assert.Equal((string[])["跨两行", "第一行", "第二行"], lines.Select(line => line.Text));
  }

  [Theory]
  [InlineData(500, 80, 160, 58)]
  [InlineData(500, 80, 270, 58)]
  [InlineData(500, 80, 270, 57)]
  [InlineData(500, 80, 270, 50)]
  [InlineData(80, 500, 420, 58)]
  public void IndentedLinesStayTogetherBesideASpanningField(double spanning, double first, double second,
    double height)
  {
    JsonElement[] blocks = [
      Block("跨两行", spanning, 100, height),
      Block("第一行", first, 101),
      Block("缩进小字", second, 141, 17),
    ];
    var lines = Project(blocks);
    Assert.Equal((string[])["跨两行", "第一行", "缩进小字"], lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Theory]
  [InlineData(81, 77, 102, 100)]
  [InlineData(110, 39.5, 100, 100)]
  [InlineData(101, 57, 100, 100)]
  [InlineData(100, 58, 100, 100)]
  [InlineData(100, 58, 102, 101)]
  [InlineData(101, 90, 103, 100)]
  [InlineData(101, 57, 100, 102)]
  public void MiddleColumnSpanningBothRowsDoesNotInterruptEitherPair(
    double top, double height, double firstLeft, double firstRight)
  {
    JsonElement[] blocks = [
      Block("编号甲", 80, firstLeft), Block("金额甲", 640, firstRight),
      Block("跨两行", 340, top, height),
      Block("编号乙", 80, 141, 17), Block("金额乙", 640, 141, 17),
    ];
    var lines = Project(blocks);
    string[] values = [.. lines.Select(line => line.Text)];
    Assert.Equal(5, values.Length);
    int left = Array.IndexOf(values, "编号甲");
    Assert.Equal(left + 1, Array.IndexOf(values, "金额甲"));
    Assert.Equal(Array.IndexOf(values, "编号乙") + 1, Array.IndexOf(values, "金额乙"));
    Assert.True(left < Array.IndexOf(values, "编号乙"));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Fact]
  public void PreviousThreeColumnRowDoesNotTurnASpanningLabelIntoAnAmountField()
  {
    JsonElement[] blocks = [
      Block("编号零", 80, 50), Block("件零", 340, 50), Block("金额零", 640, 50),
      Block("编号甲", 80, 100), Block("跨两行", 340, 101, 57), Block("金额甲", 640, 100),
      Block("编号乙", 80, 141, 17), Block("金额乙", 640, 141, 17),
    ];
    var lines = Project(blocks);
    Assert.Equal((string[])["编号零", "件零", "金额零", "跨两行", "编号甲", "金额甲", "编号乙", "金额乙"],
      lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void SmallerAmountsOnASlopeDoNotTurnTheFirstPriceIntoASpanningLabel(bool mirrored)
  {
    JsonElement[] blocks = [
      Block("编号甲", 80, mirrored ? 115 : 100, mirrored ? 34 : 40),
      Block("金额甲", 640, mirrored ? 100 : 115, mirrored ? 40 : 34),
      Block("编号乙", 80, mirrored ? 150 : 141, mirrored ? 12 : 16),
      Block("金额乙", 640, mirrored ? 141 : 150, mirrored ? 16 : 12),
    ];
    var lines = Project(blocks);
    Assert.Equal((string[])["编号甲", "金额甲", "编号乙", "金额乙"], lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Theory]
  [InlineData(false, 159)]
  [InlineData(true, 159)]
  [InlineData(true, 157)]
  [InlineData(false, 157)]
  [InlineData(true, 157, 46)]
  [InlineData(true, 157, 46, true)]
  [InlineData(true, 157, 46, false, 190d)]
  [InlineData(true, 157, 46, false, 175d)]
  public void SubtotalBelowAMergedColumnDoesNotBreakEarlierRows(
    bool includeOtherColumns, double subtotalTop, double mergedHeight = 48, bool withNextRow = false,
    double? footerTop = null)
  {
    List<JsonElement> blocks = [
      Block("编号甲", 80, 100), Block("跨两行", 340, 110, mergedHeight), Block("金额甲", 640, 100),
      Block("编号乙", 80, 141, 17), Block("金额乙", 640, 141, 17),
      Block("小计", 340, subtotalTop, 17),
    ];
    if (includeOtherColumns)
    {
      blocks.Add(Block("编号丙", 80, 159, 17));
      blocks.Add(Block("金额丙", 640, 159, 17));
    }
    if (withNextRow)
    {
      blocks.Add(Block("编号丁", 80, 177, 17));
      blocks.Add(Block("件数丁", 340, 177, 17));
      blocks.Add(Block("金额丁", 640, 177, 17));
    }
    if (footerTop is { } y) blocks.Add(Block("合计", 340, y, 32));
    var lines = Project([.. blocks]);
    if (footerTop is not null)
      Assert.Equal((string[])["编号丙", "小计", "金额丙", "合计"], lines.Skip(5).Select(line => line.Text));
    Assert.Equal((string[])["跨两行", "编号甲", "金额甲", "编号乙", "金额乙"],
      lines.Take(5).Select(line => line.Text));
    if (withNextRow)
      Assert.Equal((string[])["编号丙", "小计", "金额丙", "编号丁", "件数丁", "金额丁"],
        lines.Skip(5).Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.AsEnumerable().Reverse()]));
  }

  [Theory]
  [InlineData(340, 141, 158, 159)]
  [InlineData(340, 144, 158, 159)]
  [InlineData(229, 141, 158, 159)]
  [InlineData(491, 144, 158, 159)]
  [InlineData(340, 149, 166, 165)]
  public void ALowerPriceDoesNotMakeTheThirdRowSubtotalPartOfTheSecond(
    double middle, double secondPrice, double bottom, double thirdPrice)
  {
    JsonElement[] blocks = [
      Block("编号甲", 80, 100), Block("金额甲", 640, 108, 36), Block("跨两行", middle, 110, 48),
      Block("编号乙", 80, 141, 17), Block("金额乙", 640, secondPrice, bottom - secondPrice),
      Block("编号丙", 80, 159, 17), Block("小计", middle, 157, 17), Block("金额丙", 640, thirdPrice, 17),
    ];
    var lines = Project(blocks);
    Assert.Equal((string[])["跨两行", "编号甲", "金额甲", "编号乙", "金额乙", "编号丙", "小计", "金额丙"],
      lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Theory]
  [InlineData(true, 158)]
  [InlineData(true, 166)]
  [InlineData(false, 158)]
  public void ASubtotalCanReopenTheMiddleColumnBelowTwoSlopingRows(bool includePrices, double subtotalTop)
  {
    var blocks = new List<JsonElement>
    {
      Block("编号甲", 80, 109), Block("金额甲", 640, 100), Block("跨两行", 340, 100, 58),
      Block("编号乙", 80, 150, 16), Block("金额乙", 640, 141, 16), Block("小计", 340, subtotalTop, 16),
    };
    if (includePrices)
    {
      blocks.Add(Block("编号丙", 80, 166, 16));
      blocks.Add(Block("金额丙", 640, 157, 16));
    }
    string[] expected = ["跨两行", "编号甲", "金额甲", "编号乙", "金额乙"];
    var lines = Project([.. blocks]);
    string[] rows = includePrices ? [.. expected, "编号丙", "小计", "金额丙"] : [.. expected, "小计"];
    Assert.Equal(rows, lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.AsEnumerable().Reverse()]));
  }

  [Theory]
  [InlineData(150, 40)]
  [InlineData(149, 40)]
  [InlineData(141, 31)]
  [InlineData(141, 32)]
  [InlineData(141, 31, 10)]
  public void AdjacentLowerColumnsSupportOneAnotherWhenTheNextRowUsesSmallPrint(
    double secondAmount, double amountHeight, double quantityHeight = 16)
  {
    JsonElement[] blocks = [
      Block("编号甲", 80, 100), Block("件数甲", 340, 109), Block("金额甲", 640, 109, amountHeight),
      Block("编号乙", 80, 141, 16), Block("件数乙", 340, 150, quantityHeight), Block("金额乙", 640, secondAmount, 16),
    ];
    var lines = Project(blocks);
    Assert.Equal((string[])["编号甲", "件数甲", "金额甲", "编号乙", "件数乙", "金额乙"], lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Fact]
  public void MultipleSlopingColumnsUseTheMeasuredRowToKeepTheirOrder()
  {
    var lines = Project(
      Block("甲一", 45, 109, 36), Block("甲二", 230, 106, 36),
      Block("甲三", 415, 103, 36), Block("甲四", 600, 100, 36),
      Block("乙一", 45, 147, 12), Block("乙二", 230, 143, 12),
      Block("乙三", 415, 140, 12), Block("乙四", 600, 136, 12));
    Assert.Equal((string[])["甲一", "甲二", "甲三", "甲四", "乙一", "乙二", "乙三", "乙四"],
      lines.Select(line => line.Text));
  }

  [Theory]
  [InlineData(109)]
  [InlineData(110)]
  public void SlopingColumnsKeepThePriceBesideItsOwnNumber(double priceTop)
  {
    var lines = Project(Block("编号甲", 80, 100), Block("金额甲", 640, priceTop),
      Block("编号乙", 80, 141, 16), Block("金额乙", 640, 149, 16));
    Assert.Equal((string[])["编号甲", "金额甲", "编号乙", "金额乙"], lines.Select(line => line.Text));
  }

  [Theory]
  [InlineData(100, 109, 141, 150)]
  [InlineData(109, 100, 150, 141)]
  public void ParallelRowsRetainTheirOrderWhenTheSecondRowUsesSmallPrint(
    double idTop, double amountTop, double nextId, double nextAmount)
  {
    JsonElement[] blocks = [
      Block("编号甲", 80, idTop), Block("金额甲", 640, amountTop),
      Block("编号乙", 80, nextId, 16), Block("金额乙", 640, nextAmount, 16),
      Block("编号丙", 80, nextId + 17, 16), Block("金额丙", 640, nextAmount + 17, 16),
    ];
    var lines = Project(blocks);
    Assert.Equal((string[])["编号甲", "金额甲", "编号乙", "金额乙", "编号丙", "金额丙"], lines.Select(line => line.Text));
    Assert.Equal(lines, Project([.. blocks.Reverse()]));
  }

  [Theory]
  [InlineData(100, 109, 141, 150, 15, false)]
  [InlineData(109, 100, 150, 141, 15, false)]
  [InlineData(100, 109, 141, 150, 17, true)]
  [InlineData(109, 100, 150, 141, 17, true)]
  [InlineData(100, 109, 141, 150, 15, true)]
  public void CloseParallelRowsStayTogetherEvenWithASpanningMiddleField(
    double idTop, double amountTop, double nextId, double nextAmount, double step, bool includeSpan)
  {
    var blocks = new List<JsonElement>
    {
      Block("编号甲", 80, idTop), Block("金额甲", 640, amountTop),
      Block("编号乙", 80, nextId, 16), Block("金额乙", 640, nextAmount, 16),
      Block("编号丙", 80, nextId + step, 16), Block("金额丙", 640, nextAmount + step, 16),
    };
    if (includeSpan) blocks.Add(Block("跨两行", 340, 101, 65));
    var lines = Project([.. blocks]);
    string[] expected = ["编号甲", "金额甲", "编号乙", "金额乙", "编号丙", "金额丙"];
    Assert.Equal(includeSpan ? ["跨两行", .. expected] : expected, lines.Select(line => line.Text));
    Assert.NotNull(lines[^4].ParallelRow);
    Assert.Equal(lines[^4].ParallelRow, lines[^3].ParallelRow);
    Assert.NotEqual(lines[^3].ParallelRow, lines[^2].ParallelRow);
    Assert.Equal(lines, Project([.. blocks.AsEnumerable().Reverse()]));
  }

  [Fact]
  public void StaggeredNeighborsCannotChainIntoTheNextRow()
  {
    // 前两格纵向重叠 70%。末格虽与中间格接近，与首格仅重叠 40%。
    var lines = Project(Block("右", 670, 50), Block("左", 110, 62), Block("下", 360, 74));
    Assert.Equal((string[])["左", "右", "下"], lines.Select(line => line.Text));
    var reversedSlope = Project(Block("左", 110, 50), Block("右", 670, 62), Block("下", 360, 74));
    Assert.Equal((string[])["左", "右", "下"], reversedSlope.Select(line => line.Text));
  }
}
