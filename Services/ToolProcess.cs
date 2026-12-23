using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GenshinBrowser.Services;

/// <summary>
/// 在后台运行命令行工具（yt-dlp、ffmpeg），逐行收它的输出，始终用桌面用户的普通权限。
/// 本程序以管理员身份运行，而这些工具会自动更新、放在普通程序也能改的目录里：跟着提权运行，换掉文件的人就拿到了管理员权限。
/// 已提权时借资源管理器的令牌启动；拿不到令牌就抛异常，不退回提权运行。
/// 工具和它拉起的子进程放在同一个作业对象里：<see cref="Kill"/> 一起结束，本程序退出时也一起结束。
/// </summary>
internal sealed class ToolProcess : IDisposable
{
    /// <summary>CreateProcessWithTokenW 的命令行上限（官方文档）。更长的参数由调用方写进配置文件传（yt-dlp 的 --config-locations）。</summary>
    internal const int MaxCommandLineLength = 1024;

    private const uint CreateSuspended = 0x4;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenAssignPrimary = 0x1;
    private const uint TokenDuplicate = 0x2;
    private const uint TokenQuery = 0x8;
    private const uint TokenAdjustDefault = 0x80;
    private const uint TokenAdjustSessionId = 0x100;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const uint Infinite = 0xFFFFFFFF;

    private readonly SafeFileHandle _job;

    private ToolProcess(SafeFileHandle job, Task<int> completion)
    {
        _job = job;
        Completion = completion;
    }

    /// <summary>输出全部收完、进程退出后完成，结果是退出码。</summary>
    public Task<int> Completion { get; }

    /// <summary>
    /// 启动工具。标准输出和标准错误合在一起，按 UTF-8 逐行交给 <paramref name="onLine"/>（在后台线程调用）；标准输入为空。
    /// 启动不了时抛异常（<see cref="Win32Exception"/>、<see cref="InvalidOperationException"/>）。
    /// </summary>
    public static ToolProcess Start(string fileName, IEnumerable<string> arguments, string workingDirectory, Action<string> onLine)
    {
        var commandLine = BuildCommandLine(fileName, arguments);
        if (commandLine.Length >= MaxCommandLineLength)
        {
            throw new InvalidOperationException($"The command line is too long ({commandLine.Length} characters).");
        }

        var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var job = CreateKillOnCloseJob();
        try
        {
            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Flags = StartfUseStdHandles,
                StdInput = input.ClientSafePipeHandle.DangerousGetHandle(),
                StdOutput = output.ClientSafePipeHandle.DangerousGetHandle(),
                StdError = output.ClientSafePipeHandle.DangerousGetHandle(),
            };
            var created = CreateSuspendedProcess(fileName, commandLine, workingDirectory, ref startup);
            var process = new SafeFileHandle(created.Process, ownsHandle: true);
            using var thread = new SafeFileHandle(created.Thread, ownsHandle: true);
            if (!AssignProcessToJobObject(job, process) || ResumeThread(thread) == uint.MaxValue)
            {
                var error = new Win32Exception();
                TerminateProcess(process, 1);
                process.Dispose();
                throw error;
            }

            // 本进程手里的写入端要关掉，否则工具退出后读取端等不到结尾
            output.DisposeLocalCopyOfClientHandle();
            return new ToolProcess(job, Task.Run(() => ReadToEnd(output, process, onLine)));
        }
        catch
        {
            output.Dispose();
            job.Dispose();
            throw;
        }
    }

    /// <summary>结束工具和它拉起的所有子进程；已经退出时什么都不做。</summary>
    public void Kill()
    {
        if (!_job.IsClosed)
        {
            TerminateJobObject(_job, 1);
        }
    }

    /// <summary>关掉作业对象：还在运行的会被结束。</summary>
    public void Dispose() => _job.Dispose();

    /// <summary>按 Windows 的规则（CommandLineToArgvW）给参数加引号、转义，拼成命令行。</summary>
    internal static string BuildCommandLine(string fileName, IEnumerable<string> arguments)
    {
        var builder = new StringBuilder().Append('"').Append(fileName).Append('"');
        foreach (var argument in arguments)
        {
            builder.Append(' ');
            if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
            {
                builder.Append(argument);
                continue;
            }

            builder.Append('"');
            var backslashes = 0;
            foreach (var character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                // 引号前的反斜杠要翻倍，引号本身再加一个；其它字符前的反斜杠原样
                builder.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes).Append(character);
                backslashes = 0;
            }

            builder.Append('\\', backslashes * 2).Append('"');
        }

        return builder.ToString();
    }

    private static int ReadToEnd(AnonymousPipeServerStream output, SafeFileHandle process, Action<string> onLine)
    {
        using (process)
        using (var reader = new StreamReader(output, Encoding.UTF8))
        {
            while (reader.ReadLine() is { } line)
            {
                onLine(line);
            }

            WaitForSingleObject(process, Infinite);
            return GetExitCodeProcess(process, out var exitCode) ? unchecked((int)exitCode) : throw new Win32Exception();
        }
    }

    private static ProcessInformation CreateSuspendedProcess(
        string fileName, string commandLine, string workingDirectory, ref StartupInfo startup)
    {
        // 两个函数都可能改写命令行缓冲区，要传可写的
        var buffer = (commandLine + '\0').ToCharArray();
        ProcessInformation created;
        if (!ShellLauncher.IsElevated)
        {
            return CreateProcessW(
                fileName, buffer, IntPtr.Zero, IntPtr.Zero, inheritHandles: true,
                CreateSuspended | CreateNoWindow, IntPtr.Zero, workingDirectory, ref startup, out created)
                ? created
                : throw new Win32Exception();
        }

        // 环境变量传空：由系统按令牌所属用户新建一份，不带本进程的
        using var token = DuplicateShellToken();
        return CreateProcessWithTokenW(
            token, 0, fileName, buffer, CreateSuspended | CreateNoWindow, IntPtr.Zero, workingDirectory, ref startup, out created)
            ? created
            : throw new Win32Exception();
    }

    /// <summary>复制桌面资源管理器的令牌（桌面用户的普通权限）。</summary>
    private static SafeAccessTokenHandle DuplicateShellToken()
    {
        var shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            throw new InvalidOperationException("The desktop shell window was not found.");
        }

        GetWindowThreadProcessId(shellWindow, out var shellProcessId);
        using var shell = OpenProcess(ProcessQueryLimitedInformation, false, shellProcessId);
        if (shell.IsInvalid || !OpenProcessToken(shell, TokenDuplicate | TokenQuery | TokenAssignPrimary, out var shellToken))
        {
            throw new Win32Exception();
        }

        using (shellToken)
        {
            const uint access = TokenQuery | TokenDuplicate | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId;
            return DuplicateTokenEx(shellToken, access, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var token)
                ? token
                : throw new Win32Exception();
        }
    }

    private static SafeFileHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new JobExtendedLimits { LimitFlags = JobObjectLimitKillOnJobClose };
        if (!job.IsInvalid &&
            SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JobExtendedLimits>()))
        {
            return job;
        }

        var error = new Win32Exception();
        job.Dispose();
        throw error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION，展开了里面的 JOBOBJECT_BASIC_LIMIT_INFORMATION 和 IO_COUNTERS。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string applicationName, [In, Out] char[] commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        SafeAccessTokenHandle token, uint logonFlags, string applicationName, [In, Out] char[] commandLine, uint creationFlags,
        IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        SafeAccessTokenHandle existingToken, uint access, IntPtr attributes, int impersonationLevel, int tokenType,
        out SafeAccessTokenHandle newToken);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job, int informationClass, ref JobExtendedLimits information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);
}
