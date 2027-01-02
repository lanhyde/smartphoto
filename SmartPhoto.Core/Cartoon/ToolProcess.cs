using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SmartPhoto.Core.Cartoon;

/// <summary>
/// 运行一个外部的计算程序（docs/design/cartoon-generative.md 第 5 节）：边跑边给输出；取消、太久没动静就结束它。
/// 用 Job Object 绑住：SmartPhoto 崩溃、被结束时，系统会一起结束它，不会留在后台占显卡。
/// </summary>
public static class ToolProcess
{
    /// <param name="onText">标准输出和标准错误，来多少给多少。不会同时调用两次。</param>
    /// <param name="stallAfter">这么久没有任何输出就结束它，抛 <see cref="TimeoutException"/>。</param>
    /// <returns>退出代码。返回或抛异常时，程序一定已经结束了。</returns>
    /// <exception cref="Win32Exception">启动不了（文件不在、被拦住）。</exception>
    public static async Task<int> RunAsync(string exe, IEnumerable<string> arguments, string workingDirectory,
        Action<ReadOnlyMemory<char>> onText, TimeSpan stallAfter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var job = Job.Create();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, arguments)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        process.Start();
        try
        {
            job?.Add(process);
            // 生成时整台电脑不要太卡。程序可能已经结束了
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }

            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(stallAfter);
            var gate = new object();
            async Task PumpAsync(StreamReader reader)
            {
                var buffer = new char[4096];
                for (int n; (n = await reader.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0;)
                {
                    stall.CancelAfter(stallAfter);
                    lock (gate) onText(buffer.AsMemory(0, n));
                }
            }
            try
            {
                await Task.WhenAll(PumpAsync(process.StandardOutput), PumpAsync(process.StandardError)).ConfigureAwait(false);
                await process.WaitForExitAsync(stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
            return process.ExitCode;
        }
        finally
        {
            // 正常结束的什么都不用做。等它真的没了再回去：临时文件才删得掉
            if (!process.HasExited)
            {
                job?.Dispose();
                try { process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>关掉最后一个句柄（包括进程没了）时，里面的程序都结束。</summary>
    private sealed class Job : SafeHandleZeroOrMinusOneIsInvalid
    {
        private const int ExtendedLimitInformation = 9;
        private const uint KillOnJobClose = 0x2000;

        public Job() : base(ownsHandle: true) { }

        /// <summary>建不了时为 null：只是少了一层保险。</summary>
        public static Job? Create()
        {
            var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
            var info = new ExtendedLimits { Basic = { LimitFlags = KillOnJobClose } };
            if (!job.IsInvalid && SetInformationJobObject(job, ExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimits>())) return job;
            job.Dispose();
            return null;
        }

        public void Add(Process process)
        {
            try { AssignProcessToJobObject(this, process.SafeHandle); }
            catch (InvalidOperationException) { }   // 已经结束了
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public BasicLimits Basic;
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern Job CreateJobObjectW(IntPtr attributes, IntPtr name);
        [DllImport("kernel32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(Job job, int kind, ref ExtendedLimits info, int size);
        [DllImport("kernel32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(Job job, SafeProcessHandle process);
        [DllImport("kernel32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
