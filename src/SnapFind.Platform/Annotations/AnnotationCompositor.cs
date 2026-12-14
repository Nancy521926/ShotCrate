using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DrawingColor = System.Drawing.Color;
using DrawingMatrix = System.Drawing.Drawing2D.Matrix;

namespace SnapFind;

/// <summary>
/// 标注合成器：把 DIP 坐标的标注列表画到选区设备像素位图上，产出一张新副本。
/// 纯 System.Drawing 逻辑、无 WPF 依赖，可在单元测试中直接验证。
/// 调用方负责 Dispose 返回的 Bitmap；source 不会被修改。
/// </summary>
public static class AnnotationCompositor
{
    /// <summary>
    /// 把标注渲染到 <paramref name="source"/> 的副本上。
    /// 坐标换算：device = (annDip - regionOriginDip) * scale，regionOriginDip 为选区左上角在窗口内的 DIP 坐标。
    /// </summary>
    public static Bitmap Render(Bitmap source, IReadOnlyList<AnnotationBase>? annotations,
        PointF regionOriginDip, double scaleX, double scaleY)
    {
        var dest = source.Clone(new Rectangle(0, 0, source.Width, source.Height), PixelFormat.Format32bppArgb);
        if (annotations == null || annotations.Count == 0)
        {
            return dest;
        }

        using var g = Graphics.FromImage(dest);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Transform = new DrawingMatrix(
            (float)scaleX, 0f, 0f, (float)scaleY,
            (float)(-regionOriginDip.X * scaleX),
            (float)(-regionOriginDip.Y * scaleY));

        foreach (AnnotationBase ann in annotations)
        {
            using var pen = new Pen(ann.Color, ann.StrokeWidth)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            switch (ann)
            {
                case RectangleAnnotation r:
                    g.DrawRectangle(pen, r.RectDip.X, r.RectDip.Y, r.RectDip.Width, r.RectDip.Height);
                    break;
                case EllipseAnnotation e:
                    g.DrawEllipse(pen, e.RectDip);
                    break;
                case ArrowAnnotation a:
                    DrawArrow(g, pen, a.StartDip, a.EndDip, HeadLengthDip(a));
                    break;
                case PenAnnotation p:
                    if (p.PointsDip.Count >= 2)
                    {
                        g.DrawLines(pen, p.PointsDip.ToArray());
                    }
                    break;
                case MosaicAnnotation m:
                    {
                        int blockPx = BlockPixels(m.BlockSizeDip, scaleX);
                        Rectangle deviceRect = ToDeviceRect(m.RectDip, regionOriginDip, scaleX, scaleY);
                        // 夹到目标位图内，越界部分直接裁掉
                        deviceRect = Rectangle.Intersect(new Rectangle(0, 0, dest.Width, dest.Height), deviceRect);
                        if (deviceRect.Width <= 0 || deviceRect.Height <= 0)
                        {
                            break;
                        }
                        // 每块马赛克按当前已画内容取样：后画的马赛克正确覆盖先画的标注
                        g.Flush();
                        LazyLoadPixels(dest, out byte[] bgra, out int stride);
                        using var patch = CreateMosaicPatch(dest, bgra, stride, deviceRect, blockPx);
                        var state = g.Save();
                        g.ResetTransform(); // 补丁已是设备像素，按原始像素坐标画入
                        g.DrawImageUnscaled(patch, deviceRect.Left, deviceRect.Top);
                        g.Restore(state);
                        break;
                    }
            }
        }
        return dest;
    }

    /// <summary>
    /// 计算箭头两翼的端点（位于终点 E 靠近起点 S 的一侧）。Ui 层预览与导出共用同一几何。
    /// </summary>
    public static (PointF Head1, PointF Head2) ComputeArrowHead(PointF s, PointF e, float headDip)
    {
        double ang = Math.Atan2(e.Y - s.Y, e.X - s.X);
        const double spread = 0.52; // ≈30°
        return (
            new PointF(
                e.X - (float)(Math.Cos(ang - spread) * headDip),
                e.Y - (float)(Math.Sin(ang - spread) * headDip)),
            new PointF(
                e.X - (float)(Math.Cos(ang + spread) * headDip),
                e.Y - (float)(Math.Sin(ang + spread) * headDip)));
    }

    private static void DrawArrow(Graphics g, Pen pen, PointF s, PointF e, float headDip)
    {
        g.DrawLine(pen, s, e);
        (PointF h1, PointF h2) = ComputeArrowHead(s, e, headDip);
        g.DrawLine(pen, e, h1);
        g.DrawLine(pen, e, h2);
    }

    private static float HeadLengthDip(AnnotationBase a) => Math.Clamp(a.StrokeWidth * 4f, 8f, 16f);

    private static int BlockPixels(float blockSizeDip, double scaleX) =>
        Math.Max(3, (int)Math.Round(blockSizeDip * scaleX));

    private static Rectangle ToDeviceRect(RectangleF rectDip, PointF originDip, double scaleX, double scaleY)
    {
        int left = (int)Math.Floor((rectDip.Left - originDip.X) * scaleX);
        int top = (int)Math.Floor((rectDip.Top - originDip.Y) * scaleY);
        int right = (int)Math.Ceiling((rectDip.Right - originDip.X) * scaleX);
        int bottom = (int)Math.Ceiling((rectDip.Bottom - originDip.Y) * scaleY);
        return new Rectangle(left, top, right - left, bottom - top);
    }

    private static void LazyLoadPixels(Bitmap bitmap, out byte[] bgra, out int stride)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            stride = data.Stride;
            bgra = new byte[stride * bitmap.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// 生成马赛克补丁：对源图 <paramref name="deviceRect"/> 区域按 <paramref name="blockPx"/> 分块求平均色。
    /// 块网格以 deviceRect 左上角为原点对齐，相邻/重叠马赛克不错位。
    /// </summary>
    public static Bitmap CreateMosaicPatch(Bitmap source, byte[] bgra, int stride, Rectangle deviceRect, int blockPx)
    {
        if (blockPx < 1) blockPx = 1;
        int cols = (deviceRect.Width + blockPx - 1) / blockPx;
        int rows = (deviceRect.Height + blockPx - 1) / blockPx;
        var patch = new Bitmap(deviceRect.Width, deviceRect.Height, PixelFormat.Format32bppArgb);

        long[] sumB = new long[cols * rows];
        long[] sumG = new long[cols * rows];
        long[] sumR = new long[cols * rows];
        int[] count = new int[cols * rows];

        for (int y = 0; y < deviceRect.Height; y++)
        {
            int sy = deviceRect.Top + y;
            int rowOffset = sy * stride;
            for (int x = 0; x < deviceRect.Width; x++)
            {
                int px = (deviceRect.Left + x) * 4;
                int bi = (y / blockPx) * cols + (x / blockPx);
                sumB[bi] += bgra[rowOffset + px];
                sumG[bi] += bgra[rowOffset + px + 1];
                sumR[bi] += bgra[rowOffset + px + 2];
                count[bi]++;
            }
        }

        var pd = patch.LockBits(new Rectangle(0, 0, patch.Width, patch.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] row = new byte[patch.Width * 4];
            for (int y = 0; y < patch.Height; y++)
            {
                for (int x = 0; x < patch.Width; x++)
                {
                    int bi = (y / blockPx) * cols + (x / blockPx);
                    int n = count[bi];
                    int o = x * 4;
                    row[o] = n > 0 ? (byte)(sumB[bi] / n) : (byte)0;
                    row[o + 1] = n > 0 ? (byte)(sumG[bi] / n) : (byte)0;
                    row[o + 2] = n > 0 ? (byte)(sumR[bi] / n) : (byte)0;
                    row[o + 3] = 0xFF;
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, pd.Scan0 + y * pd.Stride, row.Length);
            }
        }
        finally
        {
            patch.UnlockBits(pd);
        }
        return patch;
    }
}
