using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using SmartPhoto.Core.Cartoon;

namespace SmartPhoto.Tests;

/// <summary>运行外部计算程序：用 cmd、ping 当假程序（docs/design/cartoon-generative.md 第 5 节）。</summary>
public class ToolProcessTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    private static readonly string Ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private static async Task<(int Code, string Text)> Run(string exe, string[] args, TimeSpan stall, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        int code = await ToolProcess.RunAsync(exe, args, Path.GetTempPath(), t => text.Append(t), stall, ct);
        return (code, text.ToString());
    }

    [Fact]
    public async Task Normal_BothStreamsAndExitCode()
    {
        var (code, text) = await Run(Cmd, ["/c", "echo out& echo err 1>&2& exit 3"], Long);
        Assert.Equal(3, code);
        Assert.Contains("out", text);
        Assert.Contains("err", text);
    }

    [Fact]
    public async Task MissingProgram_Throws() =>
        await Assert.ThrowsAsync<Win32Exception>(() => Run(Path.Combine(Path.GetTempPath(), "no-such-program.exe"), [], Long));

    [Fact]
    public async Task AlreadyCancelled_DoesNotStart() =>
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Ping, ["-n", "30", "127.0.0.1"], Long, new CancellationToken(true)));

    /// <summary>取消时它正开着一个文件：回来以后那个文件要能删掉，说明程序真的结束了。</summary>
    [Fact]
    public async Task Cancel_EndsTheProgramBeforeReturning()
    {
        var file = Path.GetTempFileName();
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var run = ToolProcess.RunAsync(Cmd, ["/c", $"echo start& ping -n 30 127.0.0.1 > {Path.GetFileName(file)}"], Path.GetDirectoryName(file)!,
            _ => cts.CancelAfter(500), Long, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15));
        // cmd 自己启动的 ping 也在同一个 Job 里，一起结束；句柄晚一点点才放开
        for (int i = 0; ; i++)
        {
            try { File.Delete(file); break; }
            catch (IOException) when (i < 20) { await Task.Delay(100); }
        }
    }

    [Fact]
    public async Task Silent_TimesOut()
    {
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => Run(Cmd, ["/c", "ping -n 30 127.0.0.1 > nul"], TimeSpan.FromSeconds(1)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15));
    }

    /// <summary>一直有输出就不算卡住，哪怕总时间比限制长。</summary>
    [Fact]
    public async Task SteadyOutput_IsNotAStall()
    {
        var (code, _) = await Run(Ping, ["-n", "5", "127.0.0.1"], TimeSpan.FromSeconds(3));
        Assert.Equal(0, code);
    }
}
