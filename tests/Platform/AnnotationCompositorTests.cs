using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using SnapFind;
using Xunit;

namespace SnapFind.Tests.Platform;

public class AnnotationCompositorTests
{
    private static Bitmap CreateSolid(int w, int h, Color color)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(color);
        return bmp;
    }

    private static readonly Color AnnotRed = Color.FromArgb(255, 220, 38, 38);

    private static void AssertNear(Color actual, Color expected, int tolerance = 24)
    {
        Assert.True(Math.Abs(actual.R - expected.R) <= tolerance &&
                    Math.Abs(actual.G - expected.G) <= tolerance &&
                    Math.Abs(actual.B - expected.B) <= tolerance,
            $"expected ~{expected}, got {actual}");
    }

    [Fact]
    public void Rectangle_UsesDeviceScaleAndRegionOrigin()
    {
        using Bitmap src = CreateSolid(100, 100, Color.White);
        var ann = new RectangleAnnotation
        {
            RectDip = new RectangleF(20, 20, 10, 10),
            Color = AnnotRed,
            StrokeWidth = 3
        };
        using Bitmap result = AnnotationCompositor.Render(src, new AnnotationBase[] { ann },
            new PointF(10, 10), scaleX: 2.0, scaleY: 2.0);
        // device = (20-10)*2 = 20..40，描边落在边框上，内部保持白色
        AssertNear(result.GetPixel(20, 25), AnnotRed);  // 左边框
        AssertNear(result.GetPixel(40, 25), AnnotRed);  // 右边框
        AssertNear(result.GetPixel(30, 30), Color.White); // 内部
        AssertNear(result.GetPixel(10, 10), Color.White); // 界外
    }

    [Fact]
    public void Render_DoesNotMutateSource()
    {
        using Bitmap src = CreateSolid(60, 60, Color.White);
        var ann = new EllipseAnnotation
        {
            RectDip = new RectangleF(10, 10, 40, 40),
            Color = AnnotRed
        };
        using Bitmap result = AnnotationCompositor.Render(src, new AnnotationBase[] { ann },
            new PointF(0, 0), 1.0, 1.0);
        Assert.NotSame(src, result);
        // 源图中心仍是白色，目标图中心是红色椭圆内部（描边附近取点验证有内容）
        AssertNear(src.GetPixel(30, 30), Color.White);
        bool anyRed = false;
        for (int y = 5; y < 55 && !anyRed; y++)
        {
            for (int x = 5; x < 55; x++)
            {
                Color c = result.GetPixel(x, y);
                if (Math.Abs(c.R - AnnotRed.R) < 24 && c.R > c.B + 60)
                {
                    anyRed = true;
                    break;
                }
            }
        }
        Assert.True(anyRed, "expected annotation drawn onto the result copy");
    }

    [Fact]
    public void Render_ClipsAnnotationOutsideBitmapWithoutThrowing()
    {
        using Bitmap src = CreateSolid(40, 40, Color.White);
        var ann = new RectangleAnnotation
        {
            RectDip = new RectangleF(-100, -100, 50, 50),
            Color = AnnotRed
        };
        using Bitmap result = AnnotationCompositor.Render(src, new AnnotationBase[] { ann },
            new PointF(0, 0), 1.0, 1.0);
        AssertNear(result.GetPixel(20, 20), Color.White);
    }

    [Fact]
    public void Mosaic_BlockAveragesSourcePixels()
    {
        using Bitmap src = new Bitmap(20, 20, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(src))
        {
            g.Clear(Color.Red);
            g.FillRectangle(Brushes.Blue, 10, 0, 10, 20);
        }
        var ann = new MosaicAnnotation
        {
            RectDip = new RectangleF(0, 0, 20, 20),
            BlockSizeDip = 10
        };
        using Bitmap result = AnnotationCompositor.Render(src, new AnnotationBase[] { ann },
            new PointF(0, 0), 1.0, 1.0);
        // blockPx = 10，左块纯红右块纯蓝
        AssertNear(result.GetPixel(5, 5), Color.Red);
        AssertNear(result.GetPixel(15, 15), Color.Blue);
        AssertNear(result.GetPixel(5, 15), Color.Red);
        AssertNear(result.GetPixel(15, 5), Color.Blue);
    }

    [Fact]
    public void ArrowHead_PlacedBehindTipWithOppositeSides()
    {
        (PointF h1, PointF h2) = AnnotationCompositor.ComputeArrowHead(new PointF(0, 0), new PointF(10, 0), 4f);
        Assert.True(h1.X < 10f);
        Assert.True(h2.X < 10f);
        Assert.True((h1.Y > 0 && h2.Y < 0) || (h1.Y < 0 && h2.Y > 0), "两翼应位于主线两侧");
    }

    [Fact]
    public void AllShapeKinds_RenderWithoutThrowing()
    {
        using Bitmap src = CreateSolid(80, 80, Color.White);
        var annotations = new List<AnnotationBase>
        {
            new RectangleAnnotation { RectDip = new RectangleF(2, 2, 20, 20) },
            new EllipseAnnotation { RectDip = new RectangleF(30, 2, 20, 20) },
            new ArrowAnnotation { StartDip = new PointF(2, 40), EndDip = new PointF(60, 60) },
            new PenAnnotation { PointsDip = { new PointF(2, 70), new PointF(30, 60), new PointF(60, 75) } },
            new MosaicAnnotation { RectDip = new RectangleF(40, 40, 30, 30), BlockSizeDip = 8 }
        };
        using Bitmap result = AnnotationCompositor.Render(src, annotations, new PointF(0, 0), 1.5, 1.5);
        Assert.NotNull(result);
        Assert.Equal(src.Width, result.Width);
    }
}
