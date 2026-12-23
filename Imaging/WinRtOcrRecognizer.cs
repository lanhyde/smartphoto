using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Ocr;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using OcrLine = SmartPhoto.Core.Ocr.OcrLine;

namespace SmartPhoto.Imaging;

/// <summary>
/// 用 Windows 自带的离线 OCR（Windows.Media.Ocr）识别照片（式样书 docs/design/ocr.md 3.1、3.3）。
///  - 原图整读进内存再解码（机械硬盘上快），按 EXIF 转正（规则和大图一样，见 WicDecoding）。
///  - 一般缩到长边 2560；长图（长边超过短边 4 倍，如长截屏）改成短边不超过 1280、长边不超过
///    OcrEngine.MaxImageDimension，整张一起识别，字不会被缩得太小。
///  - 一个引擎只认一种语言，每种语言各跑一遍。引擎按语言缓存；同一时间只识别一张。
///  - 行的外框相对转正后的原图（0..1）。
/// </summary>
public sealed class WinRtOcrRecognizer : IOcrRecognizer
{
    private const int LongSide = 2560;
    private const int TallShortSide = 1280;
    private const int MinShortSide = 200;
    private const double TallRatio = 4;

    private static readonly SemaphoreSlim s_gate = new(1);
    private readonly ConcurrentDictionary<string, OcrEngine?> _engines = new();

    /// <summary>系统里装了的识别语言（如 "zh-Hans-CN"、"ja"）。</summary>
    public static IReadOnlyList<(string Tag, string Name)> InstalledLanguages()
    {
        try { return OcrEngine.AvailableRecognizerLanguages.Select(l => (l.LanguageTag, l.DisplayName)).ToList(); }
        catch (Exception) { return []; }
    }

    /// <summary>默认识别语言：装了中文就加简体中文，装了日文就加日文；都没有就用装了的第一种（式样书第 9 节第 1 条）。</summary>
    public static IReadOnlyList<string> DefaultLanguages()
    {
        var installed = InstalledLanguages().Select(l => l.Tag).ToList();
        var pick = new List<string>();
        var zh = installed.FirstOrDefault(t => t.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase))
                 ?? installed.FirstOrDefault(t => t.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (zh is not null) pick.Add(zh);
        var ja = installed.FirstOrDefault(t => t.StartsWith("ja", StringComparison.OrdinalIgnoreCase));
        if (ja is not null) pick.Add(ja);
        if (pick.Count == 0 && installed.Count > 0) pick.Add(installed[0]);
        return pick;
    }

    public async Task<IReadOnlyList<OcrLanguageResult>> RecognizeAsync(string path, IReadOnlyList<string> languages, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var decoder = await WicDecoding.OpenAsync(bytes, ct).ConfigureAwait(false);
        var (ow, oh) = WicDecoding.OrientedSize(decoder);
        double shortSide = Math.Min(ow, oh), longSide = Math.Max(ow, oh);
        if (shortSide < MinShortSide) return [];   // 图标、表情

        double scale = longSide / shortSide > TallRatio
            ? Math.Min(1.0, Math.Min(TallShortSide / shortSide, OcrEngine.MaxImageDimension / longSide))
            : Math.Min(1.0, LongSide / longSide);
        using var bitmap = await WicDecoding.DecodeScaledAsync(decoder, scale, ct).ConfigureAwait(false);
        double bw = bitmap.PixelWidth, bh = bitmap.PixelHeight;

        var results = new List<OcrLanguageResult>(languages.Count);
        await s_gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var lang in languages)
            {
                ct.ThrowIfCancellationRequested();
                if (Engine(lang) is not { } engine) continue;   // 这种语言已经卸载了
                var r = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
                var lines = new List<OcrLine>(r.Lines.Count);
                foreach (var line in r.Lines)
                {
                    if (line.Words.Count == 0) continue;
                    double x0 = line.Words.Min(w => w.BoundingRect.X), y0 = line.Words.Min(w => w.BoundingRect.Y);
                    double x1 = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                    double y1 = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
                    lines.Add(new OcrLine(line.Text, (float)(x0 / bw), (float)(y0 / bh), (float)((x1 - x0) / bw), (float)((y1 - y0) / bh)));
                }
                results.Add(new OcrLanguageResult(lang, lines));
            }
        }
        finally
        {
            s_gate.Release();
        }
        return results;
    }

    private OcrEngine? Engine(string tag) =>
        _engines.GetOrAdd(tag, t =>
        {
            try
            {
                var lang = new Language(t);
                return OcrEngine.IsLanguageSupported(lang) ? OcrEngine.TryCreateFromLanguage(lang) : null;
            }
            catch (Exception) { return null; }
        });
}
