using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SysFloat.Monitoring
{
    internal enum MemoryCleanupOutcome { Trimmed, Skipped, Failed }

    internal sealed class MemoryCleanupResult
    {
        public int Trimmed { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
        public ulong? AvailableBefore { get; set; }
        public ulong? AvailableAfter { get; set; }
    }

    internal sealed class MemoryCleanupService
    {
        private readonly int _ownProcessId;
        private readonly int _sessionId;
        private readonly string _userSid;

        public MemoryCleanupService()
        {
            using (var process = Process.GetCurrentProcess())
            {
                _ownProcessId = process.Id;
                _sessionId = process.SessionId;
            }
            using (var identity = WindowsIdentity.GetCurrent()) _userSid = identity.User?.Value;
        }

        public MemoryCleanupResult Clean()
        {
            var result = new MemoryCleanupResult { AvailableBefore = AvailableMemory() };
            GetWindowThreadProcessId(GetForegroundWindow(), out int foregroundId);
            foreach (var process in Process.GetProcesses())
            using (process)
            {
                MemoryCleanupOutcome outcome = TrimProcess(process.Id, foregroundId);
                switch (outcome)
                {
                    case MemoryCleanupOutcome.Trimmed: result.Trimmed++; break;
                    case MemoryCleanupOutcome.Skipped: result.Skipped++; break;
                    default: result.Failed++; break;
                }
            }
            Thread.Sleep(100);
            result.AvailableAfter = AvailableMemory();
            return result;
        }

        internal MemoryCleanupOutcome TrimProcess(int processId, int foregroundId)
        {
            if (processId <= 0 || processId == _ownProcessId || processId == foregroundId || _userSid == null)
                return MemoryCleanupOutcome.Skipped;
            try
            {
                // 按同一个句柄验证用户、会话和关键进程状态，进程退出或 PID 复用时也保持边界。
                using (var process = OpenProcess(0x1000 | 0x0100, false, processId))
                {
                    if (process.IsInvalid || !IsProcessCritical(process, out bool critical) || critical)
                        return MemoryCleanupOutcome.Skipped;
                    if (!OpenProcessToken(process, 0x0008, out var token))
                        return MemoryCleanupOutcome.Skipped;
                    using (token)
                    using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                    {
                        if (identity.User?.Value != _userSid ||
                            !GetTokenSessionId(token, 12, out int sessionId, sizeof(int), out _) || sessionId != _sessionId)
                            return MemoryCleanupOutcome.Skipped;
                    }
                    return EmptyWorkingSet(process) ? MemoryCleanupOutcome.Trimmed : MemoryCleanupOutcome.Failed;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                ex is System.ComponentModel.Win32Exception || ex is System.Security.SecurityException ||
                ex is EntryPointNotFoundException)
            {
                return MemoryCleanupOutcome.Skipped;
            }
        }

        private static ulong? AvailableMemory()
        {
            var memory = new MemoryMonitor().GetMemoryInfo();
            return memory.percent < 0 || memory.total == 0 ? (ulong?)null : memory.total - memory.used;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenSessionId(SafeAccessTokenHandle token, int informationClass,
            out int sessionId, int size, out int returnLength);
        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyWorkingSet(SafeProcessHandle process);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    }
}
