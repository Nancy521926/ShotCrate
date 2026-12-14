using System.Collections.Generic;

namespace SnapFind;

/// <summary>截图标注工具种类。None 表示未选中工具（可拖动/缩放选区）。</summary>
public enum AnnotationTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Mosaic
}

/// <summary>
/// 标注基类。所有几何坐标均为覆盖层窗口内 DIP（与选区 LocalRect 同坐标系），
/// 导出时由 AnnotationCompositor 按 DPI 缩放换算成设备像素，保证预览与导出一致。
/// </summary>
public abstract class AnnotationBase
{
    /// <summary>标注颜色（默认标准红 #DC2626）。</summary>
    public System.Drawing.Color Color { get; set; } = System.Drawing.Color.FromArgb(255, 220, 38, 38);

    /// <summary>线宽（DIP）。</summary>
    public float StrokeWidth { get; set; } = 3f;

    /// <summary>标注在窗口 DIP 坐标系中的外接矩形（用于命中判断与图层裁剪）。</summary>
    public abstract System.Drawing.RectangleF GetBoundsDip();
}

public sealed class RectangleAnnotation : AnnotationBase
{
    public System.Drawing.RectangleF RectDip { get; set; }

    public override System.Drawing.RectangleF GetBoundsDip() => RectDip;
}

public sealed class EllipseAnnotation : AnnotationBase
{
    public System.Drawing.RectangleF RectDip { get; set; }

    public override System.Drawing.RectangleF GetBoundsDip() => RectDip;
}

public sealed class ArrowAnnotation : AnnotationBase
{
    public System.Drawing.PointF StartDip { get; set; }

    public System.Drawing.PointF EndDip { get; set; }

    public override System.Drawing.RectangleF GetBoundsDip()
    {
        float left = System.Math.Min(StartDip.X, EndDip.X);
        float top = System.Math.Min(StartDip.Y, EndDip.Y);
        float right = System.Math.Max(StartDip.X, EndDip.X);
        float bottom = System.Math.Max(StartDip.Y, EndDip.Y);
        return System.Drawing.RectangleF.FromLTRB(left, top, right, bottom);
    }
}

public sealed class PenAnnotation : AnnotationBase
{
    /// <summary>自由画笔折线顶点（窗口 DIP）。</summary>
    public List<System.Drawing.PointF> PointsDip { get; } = new List<System.Drawing.PointF>();

    public override System.Drawing.RectangleF GetBoundsDip()
    {
        if (PointsDip.Count == 0)
        {
            return System.Drawing.RectangleF.Empty;
        }
        float left = PointsDip[0].X;
        float top = PointsDip[0].Y;
        float right = PointsDip[0].X;
        float bottom = PointsDip[0].Y;
        foreach (System.Drawing.PointF p in PointsDip)
        {
            if (p.X < left) left = p.X;
            if (p.Y < top) top = p.Y;
            if (p.X > right) right = p.X;
            if (p.Y > bottom) bottom = p.Y;
        }
        return System.Drawing.RectangleF.FromLTRB(left, top, right, bottom);
    }
}

public sealed class MosaicAnnotation : AnnotationBase
{
    public System.Drawing.RectangleF RectDip { get; set; }

    /// <summary>马赛克块边长（DIP），导出时换算设备像素。</summary>
    public float BlockSizeDip { get; set; } = 10f;

    public override System.Drawing.RectangleF GetBoundsDip() => RectDip;
}
