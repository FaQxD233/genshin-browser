using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using GenshinBrowser.Services;

namespace GenshinBrowser.Tests;

/// <summary>命令行工具的启动、逐行输出和结束。测试进程是普通权限，借资源管理器令牌的那条路要在真机上以管理员身份验证。</summary>
public sealed class ToolProcessTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Theory]
    [InlineData("plain")]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData(@"D:\录屏\深渊 12 层\")]
    [InlineData(@"D:\no-space\")]
    [InlineData("say \"hi\"")]
    [InlineData(@"slash\""quote")]
    [InlineData("%(title)s.%(ext)s")]
    public void BuildCommandLine_RoundTripsThroughWindowsParser(string argument)
    {
        var commandLine = ToolProcess.BuildCommandLine(@"C:\Program Files\tool.exe", [argument, "end"]);

        Assert.Equal([@"C:\Program Files\tool.exe", argument, "end"], SplitCommandLine(commandLine));
    }

    [Fact]
    public async Task Start_ReportsOutputAndErrorLinesAndExitCode()
    {
        var lines = new ConcurrentQueue<string>();

        using var process = ToolProcess.Start(
            Cmd, ["/d", "/c", "echo one&echo two>&2&exit 3"], Path.GetTempPath(), lines.Enqueue);

        Assert.Equal(3, await process.Completion.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(["one", "two"], lines.Select(line => line.Trim()));
    }

    [Fact]
    public async Task Kill_EndsChildProcessesToo()
    {
        // cmd 拉起 ping：只结束 cmd 的话，ping 还握着输出管道，Completion 要等它跑完 30 秒
        var started = new TaskCompletionSource();
        using var process = ToolProcess.Start(
            Cmd, ["/d", "/c", "ping -n 30 127.0.0.1&echo done"], Path.GetTempPath(), _ => started.TrySetResult());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var stopwatch = Stopwatch.StartNew();
        process.Kill();
        await process.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void Start_MissingFile_Throws()
    {
        var missing = Path.Combine(Path.GetTempPath(), "no-such-tool.exe");

        Assert.Throws<System.ComponentModel.Win32Exception>(() => ToolProcess.Start(missing, [], Path.GetTempPath(), _ => { }));
    }

    [Fact]
    public void Start_CommandLineOverLimit_Throws()
    {
        var argument = new string('a', ToolProcess.MaxCommandLineLength);

        Assert.Throws<InvalidOperationException>(() => ToolProcess.Start(Cmd, [argument], Path.GetTempPath(), _ => { }));
    }

    private static string[] SplitCommandLine(string commandLine)
    {
        var pointer = CommandLineToArgvW(commandLine, out var count);
        try
        {
            return Enumerable.Range(0, count)
                .Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * IntPtr.Size))!)
                .ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
}
