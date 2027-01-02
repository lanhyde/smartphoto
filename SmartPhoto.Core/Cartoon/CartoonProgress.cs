namespace SmartPhoto.Core.Cartoon;

/// <summary>
/// 进度条和还要多久（docs/design/cartoon-generative.md 第 3 节）。模型只在画完一步时报一次，一步十几秒，中间按时间推算。
/// 第一次按平均速度估，以后用上次的；画完一步就按这一步的实际用时改。只会往前，不会倒退。
/// </summary>
/// <param name="expectedSeconds"><see cref="ExpectedSeconds"/>。</param>
public sealed class CartoonProgress(double expectedSeconds)
{
    /// <summary>GTX 1080 上实测 57–69 秒，和像素数成正比。</summary>
    public const double DefaultSecondsPerMegapixel = 75;

    // 各段大约占多少：载入和读照片、画、转成图片并保存
    private const double LoadingShare = 0.10, DrawingShare = 0.82, FinishingShare = 0.08;

    private readonly double _expected = Math.Max(1, expectedSeconds);
    private CartoonStage _stage;
    private int _step;
    private double _since, _from, _width = LoadingShare, _total = Math.Max(1, expectedSeconds);

    /// <param name="secondsPerMegapixel">上次的用时除以百万像素；没有时 null。</param>
    public static double ExpectedSeconds(int width, int height, double? secondsPerMegapixel) =>
        (secondsPerMegapixel is > 0 and < 10_000 ? secondsPerMegapixel.Value : DefaultSecondsPerMegapixel) * width * height / 1e6;

    /// <param name="elapsedSeconds">从启动程序算起。</param>
    /// <returns>比例 0..1，还要多少秒。</returns>
    public (double Fraction, double SecondsLeft) At(CartoonOutput output, double elapsedSeconds)
    {
        if (output.Stage != _stage || output.Step != _step) Move(output, elapsedSeconds);
        if (_stage == CartoonStage.Saved) return (1, 0);
        double into = Math.Max(0, elapsedSeconds - _since) / (_width * _total);
        // 比预计慢：停在这一段快结束的地方等
        double fraction = _from + _width * Math.Min(0.95, into);
        return (fraction, (1 - fraction) * _total);
    }

    private void Move(CartoonOutput output, double now)
    {
        double step = DrawingShare / output.Steps;
        // 一次只多一步、两头都看到了，才知道一步要多久
        if (_stage == CartoonStage.Drawing && output.Step == _step + 1) _total = Math.Clamp((now - _since) / step, _expected / 10, _expected * 20);
        (_stage, _step, _since) = (output.Stage, output.Step, now);
        (_from, _width) = _stage switch
        {
            CartoonStage.Loading => (0, LoadingShare),
            CartoonStage.Drawing => (LoadingShare + step * _step, step),
            _ => (LoadingShare + DrawingShare, FinishingShare),
        };
    }
}
