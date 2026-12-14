using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingImageFormat = System.Drawing.Imaging.ImageFormat;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingPointF = System.Drawing.PointF;
using DrawingRectangleF = System.Drawing.RectangleF;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace SnapFind;

/// <summary>
/// 截图标注编辑（二开新增）：矩形 / 椭圆 / 箭头 / 画笔 / 马赛克 + 撤销，以及
/// 复制图片、保存为文件。全部新逻辑放这个 partial 文件，避开主文件的非空行上限。
/// 坐标体系：标注钉在窗口 DIP（屏幕像素）上；选区拖动/缩放只改图层 Clip；
/// 导出时 AnnotationCompositor 按 (annDip - LocalRect.TopLeft) * scale 换算设备像素。
/// </summary>
public partial class CaptureOverlayWindow
{
    private static readonly SolidColorBrush DefaultAnnotationBrush = CreateFrozenBrush(
        System.Windows.Media.Color.FromRgb(220, 38, 38));

    private AnnotationTool _annotationTool = AnnotationTool.None;

    /// <summary>正在标注的目标选区。</summary>
    private SelectedRegionItem? _strokeRegion;

    private Point _strokeStart;

    private Point _strokeEnd;

    private readonly List<Point> _penPoints = new List<Point>();

    /// <summary>标注撤销栈（按绘制顺序；删除选区时清空，区域撤销由主文件 _historyStack 负责）。</summary>
    private readonly Stack<AnnotationUndoEntry> _annotationUndoStack = new Stack<AnnotationUndoEntry>();

    /// <summary>每个已提交选区的标注图层（key = SelectedRegionItem.Id），纯展示不接鼠标。</summary>
    private readonly Dictionary<Guid, Canvas> _annotationLayers = new Dictionary<Guid, Canvas>();

    private FrameworkElement? _previewShape;

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush GetAnnotationBrush(DrawingColor color)
    {
        if (color.R == 220 && color.G == 38 && color.B == 38 && color.A == 255)
        {
            return DefaultAnnotationBrush;
        }
        return CreateFrozenBrush(System.Windows.Media.Color.FromArgb(color.A, color.R, color.G, color.B));
    }

    // ---------- 工具条按钮 ----------

    private void RectToolButton_Click(object sender, RoutedEventArgs e) => ToggleAnnotationTool(AnnotationTool.Rectangle);

    private void EllipseToolButton_Click(object sender, RoutedEventArgs e) => ToggleAnnotationTool(AnnotationTool.Ellipse);

    private void ArrowToolButton_Click(object sender, RoutedEventArgs e) => ToggleAnnotationTool(AnnotationTool.Arrow);

    private void PenToolButton_Click(object sender, RoutedEventArgs e) => ToggleAnnotationTool(AnnotationTool.Pen);

    private void MosaicToolButton_Click(object sender, RoutedEventArgs e) => ToggleAnnotationTool(AnnotationTool.Mosaic);

    private void ToggleAnnotationTool(AnnotationTool tool)
    {
        if (_interaction == WindowInteraction.AnnotationDrawing)
        {
            CancelCurrentStroke();
        }
        _annotationTool = _annotationTool == tool ? AnnotationTool.None : tool;
        ApplyAnnotationUiState();
    }

    // ---------- 鼠标分发（由主文件三处调用点进入） ----------

    /// <summary>工具激活且按在某个选区内 → 开始一笔标注；否则返回 false 走原框选/拖动逻辑。</summary>
    private bool TryBeginAnnotation(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _interaction != WindowInteraction.Idle)
        {
            return false;
        }
        if (_annotationTool == AnnotationTool.None || _selectedRegions.Count == 0)
        {
            return false;
        }
        Point pos = e.GetPosition(this);
        SelectedRegionItem? target = null;
        for (int i = _selectedRegions.Count - 1; i >= 0; i--)
        {
            if (_selectedRegions[i].LocalRect.Contains(pos))
            {
                target = _selectedRegions[i];
                break;
            }
        }
        if (target == null)
        {
            return false; // 空白处按下 = 开始新框选
        }
        if (!_annotationLayers.TryGetValue(target.Id, out Canvas? layer))
        {
            SyncAnnotationLayer();
            if (!_annotationLayers.TryGetValue(target.Id, out layer))
            {
                return false;
            }
        }
        _strokeRegion = target;
        _strokeStart = ClampToRect(pos, target.LocalRect);
        _strokeEnd = _strokeStart;
        _interaction = WindowInteraction.AnnotationDrawing;
        _penPoints.Clear();
        if (_annotationTool == AnnotationTool.Pen)
        {
            _penPoints.Add(_strokeStart);
        }
        _previewShape = CreatePreviewElement(_annotationTool, layer);
        UpdatePreviewShape(_strokeEnd);
        CaptureMouse();
        e.Handled = true;
        return true;
    }

    private void UpdateAnnotationPreview(Point position)
    {
        if (_strokeRegion == null || _previewShape == null)
        {
            return;
        }
        Point clamped = ClampToRect(position, _strokeRegion.LocalRect);
        _strokeEnd = clamped;
        if (_annotationTool == AnnotationTool.Pen)
        {
            // 采样间距 2 DIP，避免点太密；GDI+ 导出同样走折线，预览与导出一致
            if (_penPoints.Count == 0 || (clamped - _penPoints[_penPoints.Count - 1]).Length >= 2.0)
            {
                _penPoints.Add(clamped);
                ((Polyline)_previewShape).Points.Add(clamped);
            }
            return;
        }
        UpdatePreviewShape(clamped);
    }

    private void CommitAnnotationStroke()
    {
        SelectedRegionItem? region = _strokeRegion;
        _strokeRegion = null;
        ReleaseMouseCapture();
        _interaction = WindowInteraction.Idle;
        _previewShape = null;
        AnnotationBase? created = BuildAnnotationFromStroke();
        if (region != null && created != null)
        {
            region.Annotations.Add(created);
            _annotationUndoStack.Push(new AnnotationUndoEntry { Item = region, Annotation = created });
        }
        SyncAnnotationLayer(); // 统一重画：预览元素出局、真实标注（含马赛克补丁）入局
    }

    private void CancelCurrentStroke()
    {
        _strokeRegion = null;
        if (_interaction == WindowInteraction.AnnotationDrawing)
        {
            ReleaseMouseCapture();
            _interaction = WindowInteraction.Idle;
        }
        _previewShape = null;
        _penPoints.Clear();
        SyncAnnotationLayer();
        ApplyAnnotationUiState();
    }

    // ---------- 标注预览元素 ----------

    private FrameworkElement CreatePreviewElement(AnnotationTool tool, Canvas layer)
    {
        FrameworkElement el;
        switch (tool)
        {
            case AnnotationTool.Mosaic:
                el = new Rectangle
                {
                    Stroke = DefaultAnnotationBrush,
                    StrokeThickness = 3,
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0, 0, 0))
                };
                break;
            case AnnotationTool.Ellipse:
                el = new Ellipse { Stroke = DefaultAnnotationBrush, StrokeThickness = 3 };
                break;
            case AnnotationTool.Arrow:
                el = new Path
                {
                    Stroke = DefaultAnnotationBrush,
                    StrokeThickness = 3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                break;
            case AnnotationTool.Pen:
                el = new Polyline
                {
                    Stroke = DefaultAnnotationBrush,
                    StrokeThickness = 3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                break;
            default:
                el = new Rectangle { Stroke = DefaultAnnotationBrush, StrokeThickness = 3 };
                break;
        }
        el.IsHitTestVisible = false;
        layer.Children.Add(el);
        return el;
    }

    private void UpdatePreviewShape(Point end)
    {
        if (_previewShape == null)
        {
            return;
        }
        Rect r = NormalizeRect(_strokeStart, end);
        switch (_previewShape)
        {
            case Rectangle rectEl:
                Canvas.SetLeft(rectEl, r.Left);
                Canvas.SetTop(rectEl, r.Top);
                rectEl.Width = r.Width;
                rectEl.Height = r.Height;
                break;
            case Ellipse ell:
                Canvas.SetLeft(ell, r.Left);
                Canvas.SetTop(ell, r.Top);
                ell.Width = r.Width;
                ell.Height = r.Height;
                break;
            case Path path:
                path.Data = BuildArrowGeometry(
                    new DrawingPointF((float)_strokeStart.X, (float)_strokeStart.Y),
                    new DrawingPointF((float)end.X, (float)end.Y),
                    ArrowHeadLengthDip(3f));
                break;
        }
    }

    private AnnotationBase? BuildAnnotationFromStroke()
    {
        Rect r = NormalizeRect(_strokeStart, _strokeEnd);
        switch (_annotationTool)
        {
            case AnnotationTool.Rectangle:
                return r.Width > 1 && r.Height > 1
                    ? new RectangleAnnotation { RectDip = ToDrawingRectF(r) }
                    : null;
            case AnnotationTool.Ellipse:
                return r.Width > 1 && r.Height > 1
                    ? new EllipseAnnotation { RectDip = ToDrawingRectF(r) }
                    : null;
            case AnnotationTool.Arrow:
                return _strokeStart != _strokeEnd
                    ? new ArrowAnnotation
                    {
                        StartDip = new DrawingPointF((float)_strokeStart.X, (float)_strokeStart.Y),
                        EndDip = new DrawingPointF((float)_strokeEnd.X, (float)_strokeEnd.Y)
                    }
                    : null;
            case AnnotationTool.Pen:
                if (_penPoints.Count < 2)
                {
                    return null;
                }
                var pen = new PenAnnotation();
                foreach (Point p in _penPoints)
                {
                    pen.PointsDip.Add(new DrawingPointF((float)p.X, (float)p.Y));
                }
                return pen;
            case AnnotationTool.Mosaic:
                return r.Width > 1 && r.Height > 1
                    ? new MosaicAnnotation { RectDip = ToDrawingRectF(r) }
                    : null;
            default:
                return null;
        }
    }

    // ---------- 选区图层 ----------

    /// <summary>按当前选区列表重建全部标注图层；主文件 RedrawCommittedRegions 末尾调用。</summary>
    private void SyncAnnotationLayer()
    {
        AnnotationCanvas.Children.Clear();
        _annotationLayers.Clear();
        foreach (SelectedRegionItem item in _selectedRegions)
        {
            var layer = new Canvas
            {
                IsHitTestVisible = false,
                SnapsToDevicePixels = true,
                Clip = new RectangleGeometry(item.LocalRect)
            };
            AnnotationCanvas.Children.Add(layer);
            _annotationLayers[item.Id] = layer;
            RenderRegionAnnotations(item, layer);
        }
        ApplyAnnotationUiState();
    }

    /// <summary>选区拖动/缩放中同步图层裁剪（标注钉在原屏幕像素上不跟随）。</summary>
    private void UpdateAnnotationLayerClip(int index, Rect rect)
    {
        if (index >= 0 && index < _selectedRegions.Count &&
            _annotationLayers.TryGetValue(_selectedRegions[index].Id, out Canvas? layer))
        {
            layer.Clip = new RectangleGeometry(rect);
        }
    }

    private void RenderRegionAnnotations(SelectedRegionItem item, Canvas layer)
    {
        foreach (AnnotationBase ann in item.Annotations)
        {
            SolidColorBrush brush = GetAnnotationBrush(ann.Color);
            switch (ann)
            {
                case RectangleAnnotation r:
                    var rectEl = new Rectangle
                    {
                        Stroke = brush,
                        StrokeThickness = r.StrokeWidth,
                        IsHitTestVisible = false
                    };
                    PlaceShape(rectEl, r.RectDip);
                    layer.Children.Add(rectEl);
                    break;
                case EllipseAnnotation e:
                    var ell = new Ellipse
                    {
                        Stroke = brush,
                        StrokeThickness = e.StrokeWidth,
                        IsHitTestVisible = false
                    };
                    PlaceShape(ell, e.RectDip);
                    layer.Children.Add(ell);
                    break;
                case ArrowAnnotation a:
                    var path = new Path
                    {
                        Stroke = brush,
                        StrokeThickness = a.StrokeWidth,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                        Data = BuildArrowGeometry(a.StartDip, a.EndDip, ArrowHeadLengthDip(a.StrokeWidth)),
                        IsHitTestVisible = false
                    };
                    layer.Children.Add(path);
                    break;
                case PenAnnotation p:
                    var poly = new Polyline
                    {
                        Stroke = brush,
                        StrokeThickness = p.StrokeWidth,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        StrokeLineJoin = PenLineJoin.Round,
                        IsHitTestVisible = false
                    };
                    foreach (DrawingPointF pt in p.PointsDip)
                    {
                        poly.Points.Add(new Point(pt.X, pt.Y));
                    }
                    layer.Children.Add(poly);
                    break;
                case MosaicAnnotation m:
                    RenderMosaicImage(item, m, layer);
                    break;
            }
        }
    }

    private void RenderMosaicImage(SelectedRegionItem item, MosaicAnnotation m, Canvas layer)
    {
        var regionDip = new DrawingRectangleF(
            (float)item.LocalRect.Left, (float)item.LocalRect.Top,
            (float)item.LocalRect.Width, (float)item.LocalRect.Height);
        DrawingRectangleF clamped = DrawingRectangleF.Intersect(m.RectDip, regionDip);
        if (clamped.Width <= 0 || clamped.Height <= 0)
        {
            return;
        }
        // 与合成器同一套 DIP→设备像素换算；补丁 1:1 贴回 DIP 区域
        int left = (int)Math.Floor((clamped.Left - item.LocalRect.Left) * _scaleX);
        int top = (int)Math.Floor((clamped.Top - item.LocalRect.Top) * _scaleY);
        int right = (int)Math.Ceiling((clamped.Right - item.LocalRect.Left) * _scaleX);
        int bottom = (int)Math.Ceiling((clamped.Bottom - item.LocalRect.Top) * _scaleY);
        var deviceRect = System.Drawing.Rectangle.Intersect(
            new System.Drawing.Rectangle(0, 0, item.Bitmap.Width, item.Bitmap.Height),
            new System.Drawing.Rectangle(left, top, right - left, bottom - top));
        if (deviceRect.Width <= 0 || deviceRect.Height <= 0)
        {
            return;
        }
        byte[] bgra = GetRegionPixels(item.Bitmap, out int stride);
        int blockPx = Math.Max(3, (int)Math.Round(m.BlockSizeDip * _scaleX));
        using var patch = AnnotationCompositor.CreateMosaicPatch(item.Bitmap, bgra, stride, deviceRect, blockPx);
        BitmapSource source = BitmapToSource(patch);
        var img = new Image
        {
            Source = source,
            Stretch = Stretch.Fill,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
        Canvas.SetLeft(img, clamped.Left);
        Canvas.SetTop(img, clamped.Top);
        img.Width = clamped.Width;
        img.Height = clamped.Height;
        layer.Children.Add(img);
    }

    private static byte[] GetRegionPixels(DrawingBitmap bitmap, out int stride)
    {
        var data = bitmap.LockBits(
            new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, DrawingPixelFormat.Format32bppArgb);
        try
        {
            stride = data.Stride;
            var buffer = new byte[stride * bitmap.Height];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static BitmapSource BitmapToSource(DrawingBitmap bitmap)
    {
        IntPtr hBitmap = bitmap.GetHbitmap();
        try
        {
            BitmapSource source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            if (source.CanFreeze)
            {
                source.Freeze();
            }
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private static Geometry BuildArrowGeometry(DrawingPointF start, DrawingPointF end, float headDip)
    {
        (DrawingPointF h1, DrawingPointF h2) = AnnotationCompositor.ComputeArrowHead(start, end, headDip);
        var group = new GeometryGroup();
        group.Children.Add(new LineGeometry(new Point(start.X, start.Y), new Point(end.X, end.Y)));
        group.Children.Add(new LineGeometry(new Point(end.X, end.Y), new Point(h1.X, h1.Y)));
        group.Children.Add(new LineGeometry(new Point(end.X, end.Y), new Point(h2.X, h2.Y)));
        return group;
    }

    private static float ArrowHeadLengthDip(float strokeWidth) => Math.Clamp(strokeWidth * 4f, 8f, 16f);

    private static void PlaceShape(System.Windows.Shapes.Shape shape, DrawingRectangleF rectDip)
    {
        Canvas.SetLeft(shape, rectDip.Left);
        Canvas.SetTop(shape, rectDip.Top);
        shape.Width = Math.Max(0, rectDip.Width);
        shape.Height = Math.Max(0, rectDip.Height);
    }

    // ---------- 工具条与命中状态联动 ----------

    private void ApplyAnnotationUiState()
    {
        bool multi = ConfigManager.Current.MultiRegionSelection;
        bool has = _selectedRegions.Count > 0;
        AnnotationToolPanel.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        CountBadgeBorder.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        SwitchWindowButton.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        CopyImageButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SaveImageButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has)
        {
            _annotationTool = AnnotationTool.None;
        }
        bool drawing = _annotationTool != AnnotationTool.None;
        // 绘图时整层关掉命中：选区边框 / 缩放手柄 / 药丸一行都不挡鼠标
        CommittedRegionsCanvas.IsHitTestVisible = !drawing;
        foreach (Border pill in _regionPills.Values)
        {
            pill.Visibility = multi && !drawing ? Visibility.Visible : Visibility.Collapsed;
        }
        if (drawing)
        {
            foreach (Dictionary<ResizeHandle, Border> handles in _regionHandles.Values)
            {
                foreach (Border handle in handles.Values)
                {
                    handle.Visibility = Visibility.Collapsed;
                }
            }
        }
        else
        {
            for (int i = 0; i < _selectedRegions.Count; i++)
            {
                PositionRegionHandles(i, _selectedRegions[i].LocalRect);
            }
        }
        RectToolButton.IsChecked = _annotationTool == AnnotationTool.Rectangle;
        EllipseToolButton.IsChecked = _annotationTool == AnnotationTool.Ellipse;
        ArrowToolButton.IsChecked = _annotationTool == AnnotationTool.Arrow;
        PenToolButton.IsChecked = _annotationTool == AnnotationTool.Pen;
        MosaicToolButton.IsChecked = _annotationTool == AnnotationTool.Mosaic;
        UndoButton.Visibility = _historyStack.Count > 0 || _annotationUndoStack.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ---------- 撤销 ----------

    /// <summary>Ctrl+Z / 撤销按钮：正在画先取消笔画；否则先弹标注撤销栈，空了再走区域撤销。</summary>
    private void UndoLastActionOrAnnotation()
    {
        if (_interaction == WindowInteraction.AnnotationDrawing)
        {
            CancelCurrentStroke();
            return;
        }
        if (_annotationUndoStack.Count > 0)
        {
            AnnotationUndoEntry entry = _annotationUndoStack.Pop();
            entry.Item?.Annotations.Remove(entry.Annotation);
            SyncAnnotationLayer();
            return;
        }
        UndoLastAction(); // 主文件原有区域撤销（删除/排序）
    }

    // ---------- 单选提交与主执行按钮 ----------

    /// <summary>单选模式：框选结束提交为选区并显示工具条（原 717-723 直接 OCR 的分支被替换成这个调用）。</summary>
    private void CommitSingleRegion(DrawingBitmap bitmap, Rect localRect, Rect absoluteRect)
    {
        foreach (SelectedRegionItem old in _selectedRegions)
        {
            old.Bitmap?.Dispose();
        }
        _selectedRegions.Clear();
        _annotationUndoStack.Clear();
        foreach (RegionActionHistoryItem h in _historyStack)
        {
            if (h.ActionType == RegionActionType.Delete)
            {
                h.Item?.Bitmap?.Dispose();
            }
        }
        _historyStack.Clear();
        _annotationTool = AnnotationTool.None;
        _isBarManuallyMoved = false;
        var item = new SelectedRegionItem { Bitmap = bitmap, LocalRect = localRect, AbsoluteRect = absoluteRect };
        _selectedRegions.Add(item);
        SelectionGeometry.Rect = new Rect(0, 0, 0, 0);
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeLabelBorder.Visibility = Visibility.Collapsed;
        RedrawCommittedRegions();
        UpdateFloatingActionBar(localRect);
        ApplyAnnotationUiState();
    }

    /// <summary>主按钮（Done）：多选 = 原完成；单选 = 识别当前选区。</summary>
    private void ExecutePrimaryAction()
    {
        if (ConfigManager.Current.MultiRegionSelection)
        {
            FinishMultiSelection();
            return;
        }
        ExecuteRecognize();
    }

    /// <summary>等价原单选"框选完成即 OCR"：触发 OnScreenshotCompleted，App 侧链路零改动。</summary>
    private void ExecuteRecognize()
    {
        if (_selectedRegions.Count == 0)
        {
            return;
        }
        SelectedRegionItem item = _selectedRegions[0];
        _isCompleted = true; // 位图所有权交给 App（OCR 后由 App Dispose）
        DisposeScreenSnapshot();
        OnScreenshotCompleted?.Invoke(item.Bitmap, item.AbsoluteRect);
        Close();
    }

    /// <summary>Enter：单选取别、多选完成；未处理返回 false。</summary>
    private bool TryRecognizeOnEnter()
    {
        if (_selectedRegions.Count == 0)
        {
            return false;
        }
        if (ConfigManager.Current.MultiRegionSelection)
        {
            FinishMultiSelection();
        }
        else
        {
            ExecuteRecognize();
        }
        return true;
    }

    /// <summary>Esc 三层：取消笔画 → 退出工具 → 取消整个截图。前两层消费掉返回 true。</summary>
    private bool TryConsumeEscape()
    {
        if (_interaction == WindowInteraction.AnnotationDrawing)
        {
            CancelCurrentStroke();
            return true;
        }
        if (_annotationTool != AnnotationTool.None)
        {
            _annotationTool = AnnotationTool.None;
            ApplyAnnotationUiState();
            return true;
        }
        return false;
    }

    // ---------- 复制图片 / 保存为文件 ----------

    private void CopyImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRegions.Count == 0)
        {
            return;
        }
        DrawingBitmap? composite = null;
        try
        {
            composite = CompositeRegionsWithAnnotations();
            if (ClipboardHelper.SetImage(composite))
            {
                ToastWindow.ShowToast("ShotCrate", Localization.MsgImageCopied, null, 2600, anchorToActiveWindow: false);
                if (!ConfigManager.Current.MultiRegionSelection)
                {
                    CancelScreenshot();
                }
            }
            else
            {
                ToastWindow.ShowToast("ShotCrate", Localization.MsgCopyFailed, null, 2600, anchorToActiveWindow: false);
            }
        }
        finally
        {
            composite?.Dispose();
        }
    }

    private void SaveImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRegions.Count == 0)
        {
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Localization.SaveImageDialogTitle,
            FileName = "ShotCrate_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"),
            DefaultExt = ".png",
            AddExtension = true,
            Filter = Localization.SaveImageFilter,
            FilterIndex = 1
        };
        if (dlg.ShowDialog(this) != true)
        {
            return; // 取消保存：留在标注态，不关窗
        }
        DrawingBitmap? image = null;
        try
        {
            image = CompositeRegionsWithAnnotations();
            SaveBitmapToFile(image, dlg.FileName);
            ToastWindow.ShowToast("ShotCrate", Localization.MsgImageSaved(System.IO.Path.GetFileName(dlg.FileName)),
                null, 2600, anchorToActiveWindow: false);
            if (!ConfigManager.Current.MultiRegionSelection)
            {
                CancelScreenshot();
            }
        }
        catch
        {
            ToastWindow.ShowToast("ShotCrate", Localization.MsgImageSaveFailed, null, 2600, anchorToActiveWindow: false);
        }
        finally
        {
            image?.Dispose();
        }
    }

    /// <summary>复制/保存的成图：单区直接返回合成副本；多区垂直拼接（8 DIP 白底间隙）。</summary>
    private DrawingBitmap CompositeRegionsWithAnnotations()
    {
        var rendered = new List<DrawingBitmap>(_selectedRegions.Count);
        try
        {
            foreach (SelectedRegionItem item in _selectedRegions)
            {
                rendered.Add(AnnotationCompositor.Render(item.Bitmap, item.Annotations,
                    new DrawingPointF((float)item.LocalRect.Left, (float)item.LocalRect.Top),
                    _scaleX, _scaleY));
            }
            if (rendered.Count == 1)
            {
                DrawingBitmap single = rendered[0];
                rendered.Clear();
                return single;
            }
            int gap = Math.Max(2, (int)Math.Round(8 * _scaleY));
            int width = 0;
            int height = 0;
            foreach (DrawingBitmap b in rendered)
            {
                width = Math.Max(width, b.Width);
                height += b.Height;
            }
            height += gap * (rendered.Count - 1);
            var merged = new DrawingBitmap(width, height, DrawingPixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(merged))
            {
                g.Clear(System.Drawing.Color.White);
                int y = 0;
                foreach (DrawingBitmap b in rendered)
                {
                    g.DrawImageUnscaled(b, 0, y);
                    y += b.Height + gap;
                }
            }
            return merged;
        }
        finally
        {
            foreach (DrawingBitmap b in rendered)
            {
                b.Dispose();
            }
        }
    }

    private static void SaveBitmapToFile(DrawingBitmap bitmap, string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".jpg" || ext == ".jpeg")
        {
            var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == DrawingImageFormat.Jpeg.Guid);
            if (codec == null)
            {
                throw new InvalidOperationException("JPEG encoder missing");
            }
            using var ep = new System.Drawing.Imaging.EncoderParameters(1);
            ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
            using var stream = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write);
            bitmap.Save(stream, codec, ep);
        }
        else
        {
            bitmap.Save(path, DrawingImageFormat.Png);
        }
    }

    // ---------- 小工具 ----------

    private static Rect NormalizeRect(Point a, Point b) =>
        new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private static Point ClampToRect(Point p, Rect rect) =>
        new Point(Math.Max(rect.Left, Math.Min(p.X, rect.Right)), Math.Max(rect.Top, Math.Min(p.Y, rect.Bottom)));

    private static DrawingRectangleF ToDrawingRectF(Rect rect) =>
        new DrawingRectangleF((float)rect.Left, (float)rect.Top, (float)rect.Width, (float)rect.Height);

    private sealed class AnnotationUndoEntry
    {
        public SelectedRegionItem? Item { get; init; }

        public AnnotationBase Annotation { get; init; } = null!;
    }
}

public partial class SelectedRegionItem
{
    /// <summary>该选区的标注列表（窗口 DIP 坐标，钉在屏幕像素上）。</summary>
    public List<AnnotationBase> Annotations { get; } = new List<AnnotationBase>();
}
