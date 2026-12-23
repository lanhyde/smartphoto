using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 「调整」页的「自动」按钮（docs/design/auto-enhance.md）：把现在的画面（转正、旋转、裁剪后，调节之前）缩小到长边 384，
/// 量明暗和颜色，设八个滑块（曝光、亮度、高光、阴影、对比度、自然饱和度、色温、色调），别的不动。是普通的一步，可以撤销。
/// </summary>
public sealed partial class PhotoEditor
{
    /// <summary>这张照片的人脸框（相对转正后整张照片的 0..1）；打开时传进来。</summary>
    private IReadOnlyList<(double X, double Y, double W, double H)> _faces = [];

    private void ResetAuto(IReadOnlyList<(double X, double Y, double W, double H)>? faces)
    {
        _faces = faces ?? [];
        AutoStatusText.Visibility = Visibility.Collapsed;
    }

    private async void Auto_Click(object sender, RoutedEventArgs e)
    {
        if (Active is not { Bitmap: { } bitmap } active || Preview.Device is not { } device) return;
        AutoButton.IsEnabled = false;
        try
        {
            double srcW = active.Width, srcH = active.Height;
            var geometry = new EditRecipe { Geometry = _recipe.Geometry };
            var outSize = EditPipeline.OutputSize(srcW, srcH, geometry.Geometry, applyCrop: true);
            double scale = Math.Min(1, AutoEnhance.MeasureLongEdge / Math.Max(outSize.Width, outSize.Height));
            byte[] pixels;
            int w, h;
            var effect = EditPipeline.Build(bitmap, srcW, srcH, geometry, applyCrop: true, scale, out var px, device);
            w = (int)px.Width;
            h = (int)px.Height;
            using (var target = new CanvasRenderTarget(device, w, h, 96))
            {
                using (var ds = target.CreateDrawingSession())
                {
                    ds.Clear(Microsoft.UI.Colors.Black);
                    ds.DrawImage(effect);
                }
                pixels = target.GetPixelBytes();
            }
            (effect as IDisposable)?.Dispose();
            // 人脸框只对原照片（修补、上色过的也一样大）有效：视频、实况挑的帧、长曝光不看人脸
            var faces = !_isVideo && ReferenceEquals(active, StillForPreview)
                ? MapFaces(srcW, srcH, _recipe.Geometry, scale, w, h)
                : [];
            var stats = await Task.Run(() => AutoEnhance.Measure(pixels, w, h, faces));
            var suggestion = AutoEnhance.Suggest(stats, out var notes);
            var next = _recipe with { Adjust = AutoEnhance.Apply(_recipe.Adjust, suggestion) };
            if (next != _recipe)
            {
                Apply(null, next);
                SyncControls();
                Changed();
                UpdateBandMarks();
            }
            // 「不需要调整」：之后再动别的就藏起来（Changed 里）
            AutoStatusText.Text = L("这张照片不需要调整");
            AutoStatusText.Visibility = notes.HasFlag(AutoEnhanceNotes.NoChange) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (Preview.Device is { } d && d.IsDeviceLost(ex.HResult)) { }
        catch (Exception ex) { App.LogCrash("自动增强", ex); }
        finally
        {
            AutoButton.IsEnabled = true;
        }
    }

    /// <summary>人脸框（转正后整张的 0..1）→ 几何处理后那张小图的 0..1；转了角度的取外接框，出了画面的剪掉。</summary>
    private List<(double X, double Y, double W, double H)> MapFaces(double srcW, double srcH, GeometrySettings g, double scale, int w, int h)
    {
        var list = new List<(double, double, double, double)>();
        if (_faces.Count == 0 || w <= 0 || h <= 0) return list;
        var m = EditPipeline.GeometryMatrix(srcW, srcH, g, applyCrop: true, scale);
        foreach (var f in _faces)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var (cx, cy) in new[] { (f.X, f.Y), (f.X + f.W, f.Y), (f.X, f.Y + f.H), (f.X + f.W, f.Y + f.H) })
            {
                var p = Vector2.Transform(new Vector2((float)(cx * srcW), (float)(cy * srcH)), m);
                x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
            }
            x0 = Math.Clamp(x0 / w, 0, 1); x1 = Math.Clamp(x1 / w, 0, 1);
            y0 = Math.Clamp(y0 / h, 0, 1); y1 = Math.Clamp(y1 / h, 0, 1);
            if (x1 - x0 > 0.005 && y1 - y0 > 0.005) list.Add((x0, y0, x1 - x0, y1 - y0));
        }
        return list;
    }
}
