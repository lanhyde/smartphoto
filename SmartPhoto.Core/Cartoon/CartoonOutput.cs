using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Cartoon;

public enum CartoonStage { Loading, Drawing, Finishing, Saved }

public enum CartoonFailure { OutOfMemory, Model, Other }

/// <summary>
/// 边读边解析 sd-cli 的输出：到哪一步了、为什么失败（docs/design/cartoon-generative.md 第 3、8 节）。
/// 标准输出和标准错误各用一个解析器也行，合在一起也行。不是线程安全的。
/// </summary>
public sealed partial class CartoonOutput
{
    /// <summary>进度条每画一次以这个结尾，后面不一定马上有换行。</summary>
    private const string EraseToEnd = "\x1b[K";
    private const int MaxLine = 4096, MaxErrors = 10;

    private readonly StringBuilder _line = new();
    private readonly Queue<string> _errors = new();
    private bool _outOfMemory, _model;

    public CartoonStage Stage { get; private set; }
    /// <summary>画完了几步。</summary>
    public int Step { get; private set; }
    public int Steps { get; private set; } = CartoonCommand.Steps;

    /// <summary>最后几条错误，路径去掉了，可以写进诊断日志。</summary>
    public string Errors => string.Join('\n', _errors);

    /// <summary>读到多少给多少，可以从任何地方断开。</summary>
    public void Feed(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (c is '\r' or '\n') { Flush(); continue; }
            if (_line.Length < MaxLine) _line.Append(c);
            if (c == 'K' && EndsWithErase()) { _line.Length -= EraseToEnd.Length; Flush(); }
        }
    }

    private bool EndsWithErase() => _line.Length >= 3 && _line[^3] == '\x1b' && _line[^2] == '[';

    /// <summary>程序退出以后调用：最后一行可能没有换行。</summary>
    public void Finish() => Flush();

    private void Flush()
    {
        if (_line.Length == 0) return;
        var line = _line.ToString();
        _line.Clear();
        Read(line);
    }

    private void Read(string line)
    {
        if (Started().Match(line) is { Success: true } s)
        {
            Stage = CartoonStage.Drawing;
            Steps = Math.Max(1, int.Parse(s.Groups[1].Value, CultureInfo.InvariantCulture));
            Step = 0;
        }
        // 载入模型也有进度条，单位是 MB/s；画的时候是 s/it 或 it/s
        else if (Stage == CartoonStage.Drawing && Bar().Match(line) is { Success: true } b
            && int.Parse(b.Groups[2].Value, CultureInfo.InvariantCulture) == Steps)
        {
            Step = Math.Clamp(int.Parse(b.Groups[1].Value, CultureInfo.InvariantCulture), Step, Steps);
            if (Step == Steps) Stage = CartoonStage.Finishing;
        }
        else if (Stage == CartoonStage.Drawing && line.Contains("sample completed", StringComparison.Ordinal)) Stage = CartoonStage.Finishing;
        else if (Saved().IsMatch(line)) Stage = CartoonStage.Saved;

        // 放不进固定内存、VAE 换成分块再试：它自己会处理，不算错
        if (line.Contains("pinned memory", StringComparison.Ordinal) || line.Contains("retrying", StringComparison.Ordinal)) return;
        bool memory = MemoryError().IsMatch(line);
        _outOfMemory |= memory;
        if (!memory && !line.StartsWith("[E]", StringComparison.Ordinal)) return;
        _model |= ModelError().IsMatch(line);
        _errors.Enqueue(WithoutPaths(line));
        if (_errors.Count > MaxErrors) _errors.Dequeue();
    }

    /// <summary>程序退出以后：成功返回 null。</summary>
    /// <param name="outputExists">结果文件在不在。</param>
    public CartoonFailure? Failure(int exitCode, bool outputExists) =>
        exitCode == 0 && outputExists ? null
        : _outOfMemory ? CartoonFailure.OutOfMemory
        : _model ? CartoonFailure.Model : CartoonFailure.Other;

    private static string WithoutPaths(string line) => BarePath().Replace(QuotedPath().Replace(line, "'…'"), "…");

    [GeneratedRegex(@"sampling started: .*steps=(\d{1,4})\b")]
    private static partial Regex Started();

    [GeneratedRegex(@"\|\s*(\d{1,4})/(\d{1,4}) - .*(?:s/it|it/s)")]
    private static partial Regex Bar();

    [GeneratedRegex(@"save result image \d+ to '.*' \(success\)")]
    private static partial Regex Saved();

    [GeneratedRegex(@"out of memory|OutOfDeviceMemory|OutOfHostMemory|OutOfPoolMemory|failed to allocate|bad_alloc|bad allocation|does not fit in device memory|not enough RAM", RegexOptions.IgnoreCase)]
    private static partial Regex MemoryError();

    [GeneratedRegex(@"model family|model source|load(?:ing)? .*(?:model|tensor).*fail|fail.*load.*(?:model|tensor)", RegexOptions.IgnoreCase)]
    private static partial Regex ModelError();

    [GeneratedRegex(@"'[^']*[\\/][^']*'")]
    private static partial Regex QuotedPath();

    // 没有引号就分不清空格后面还是不是路径：到行尾都去掉
    [GeneratedRegex(@"(?:[A-Za-z]:[\\/]|\\\\).*$")]
    private static partial Regex BarePath();
}
