using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GameMaster
{
    /// <summary>
    /// Raw Win32 P/Invoke surface. Nothing in here does any policy -- see ProcessMemory.
    /// </summary>
    internal static class Native
    {
        // -- OpenProcess access rights ------------------------------------
        public const uint PROCESS_QUERY_INFORMATION = 0x0400;
        public const uint PROCESS_VM_OPERATION      = 0x0008;
        public const uint PROCESS_VM_READ           = 0x0010;
        public const uint PROCESS_VM_WRITE          = 0x0020;

        // -- Memory state -------------------------------------------------
        public const uint MEM_COMMIT  = 0x1000;
        public const uint MEM_PRIVATE = 0x20000;
        public const uint MEM_MAPPED  = 0x40000;
        public const uint MEM_IMAGE   = 0x1000000;

        // -- Memory protection --------------------------------------------
        public const uint PAGE_NOACCESS          = 0x01;
        public const uint PAGE_READONLY          = 0x02;
        public const uint PAGE_READWRITE         = 0x04;
        public const uint PAGE_WRITECOPY         = 0x08;
        public const uint PAGE_EXECUTE           = 0x10;
        public const uint PAGE_EXECUTE_READ      = 0x20;
        public const uint PAGE_EXECUTE_READWRITE = 0x40;
        public const uint PAGE_EXECUTE_WRITECOPY = 0x80;
        public const uint PAGE_GUARD             = 0x100;

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint   AllocationProtect;
            public uint   __alignment1;   // x64 padding
            public IntPtr RegionSize;
            public uint   State;
            public uint   Protect;
            public uint   Type;
            public uint   __alignment2;   // x64 padding
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_INFO
        {
            public ushort ProcessorArchitecture;
            public ushort Reserved;
            public uint   PageSize;
            public IntPtr MinimumApplicationAddress;
            public IntPtr MaximumApplicationAddress;
            public IntPtr ActiveProcessorMask;
            public uint   NumberOfProcessors;
            public uint   ProcessorType;
            public uint   AllocationGranularity;
            public ushort ProcessorLevel;
            public ushort ProcessorRevision;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint desiredAccess,
                                                [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
                                                int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadProcessMemory(IntPtr process, IntPtr baseAddress,
                                                    byte[] buffer, IntPtr size,
                                                    out IntPtr bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteProcessMemory(IntPtr process, IntPtr baseAddress,
                                                     byte[] buffer, IntPtr size,
                                                     out IntPtr bytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address,
                                                   out MEMORY_BASIC_INFORMATION buffer,
                                                   IntPtr length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool VirtualProtectEx(IntPtr process, IntPtr address, IntPtr size,
                                                   uint newProtect, out uint oldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWow64Process(IntPtr process,
                                                 [MarshalAs(UnmanagedType.Bool)] out bool wow64);

        [DllImport("kernel32.dll")]
        public static extern void GetNativeSystemInfo(out SYSTEM_INFO info);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ProcessIdToSessionId(int processId, out uint sessionId);

        /// <summary>
        /// Session 0 is reserved for services and system processes; interactive logons get
        /// session 1 and up. Falls back to "service" when the session cannot be queried,
        /// which is itself a strong hint the process is not an ordinary app.
        /// </summary>
        public static bool IsServiceSession(int processId)
        {
            uint session;
            if (!ProcessIdToSessionId(processId, out session)) return true;
            return session == 0;
        }

        // -- Service Control Manager --------------------------------------
        // Session 0 alone is not enough: per-user service hosts (svchost -k
        // UnistackSvcGroup and friends) run in the interactive session, so the SCM
        // has to be asked which pids are really services.

        private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
        private const uint SERVICE_WIN32                = 0x00000030;
        private const uint SERVICE_STATE_ALL            = 0x00000003;
        private const int  ERROR_MORE_DATA              = 234;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ENUM_SERVICE_STATUS_PROCESS
        {
            public IntPtr ServiceName;          // LPWSTR
            public IntPtr DisplayName;          // LPWSTR
            public uint   ServiceType;
            public uint   CurrentState;
            public uint   ControlsAccepted;
            public uint   Win32ExitCode;
            public uint   ServiceSpecificExitCode;
            public uint   CheckPoint;
            public uint   WaitHint;
            public uint   ProcessId;
            public uint   ServiceFlags;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string machine, string database, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode,
                   EntryPoint = "EnumServicesStatusExW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumServicesStatusEx(IntPtr scManager, int infoLevel,
                                                        uint serviceType, uint serviceState,
                                                        IntPtr services, uint bufSize,
                                                        out uint bytesNeeded,
                                                        out uint servicesReturned,
                                                        ref uint resumeHandle,
                                                        string groupName);

        /// <summary>
        /// Process ids currently hosting a Win32 service. Returns an empty set if the SCM
        /// cannot be queried -- callers then fall back to the session-0 heuristic alone.
        /// </summary>
        public static HashSet<int> GetServiceProcessIds()
        {
            HashSet<int> pids = new HashSet<int>();

            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ENUMERATE_SERVICE);
            if (scm == IntPtr.Zero) return pids;

            IntPtr buffer = IntPtr.Zero;
            try
            {
                uint needed, returned, resume = 0;

                // First call fails with ERROR_MORE_DATA and reports the size to allocate.
                if (EnumServicesStatusEx(scm, 0, SERVICE_WIN32, SERVICE_STATE_ALL,
                                         IntPtr.Zero, 0, out needed, out returned,
                                         ref resume, null))
                    return pids;   // nothing to enumerate

                if (Marshal.GetLastWin32Error() != ERROR_MORE_DATA || needed == 0)
                    return pids;

                buffer = Marshal.AllocHGlobal((int)needed);
                resume = 0;

                if (!EnumServicesStatusEx(scm, 0, SERVICE_WIN32, SERVICE_STATE_ALL,
                                          buffer, needed, out needed, out returned,
                                          ref resume, null))
                    return pids;

                int stride = Marshal.SizeOf(typeof(ENUM_SERVICE_STATUS_PROCESS));
                for (uint i = 0; i < returned; i++)
                {
                    IntPtr at = new IntPtr(buffer.ToInt64() + i * stride);
                    ENUM_SERVICE_STATUS_PROCESS status =
                        (ENUM_SERVICE_STATUS_PROCESS)Marshal.PtrToStructure(
                            at, typeof(ENUM_SERVICE_STATUS_PROCESS));

                    if (status.ProcessId != 0) pids.Add((int)status.ProcessId);
                }
            }
            catch
            {
                // Any failure just means a less precise list; not worth failing the UI over.
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                CloseServiceHandle(scm);
            }

            return pids;
        }

        // -- SeDebugPrivilege ----------------------------------------------
        public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        public const uint TOKEN_QUERY             = 0x0008;
        public const uint SE_PRIVILEGE_ENABLED    = 0x0002;
        public const string SE_DEBUG_NAME         = "SeDebugPrivilege";

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int  HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;   // always 1 here
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(IntPtr process, uint desiredAccess,
                                                   out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool LookupPrivilegeValue(string system, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AdjustTokenPrivileges(IntPtr token,
                                                        [MarshalAs(UnmanagedType.Bool)] bool disableAll,
                                                        ref TOKEN_PRIVILEGES newState,
                                                        uint bufferLength,
                                                        IntPtr previousState,
                                                        IntPtr returnLength);

        /// <summary>Best-effort SeDebugPrivilege. Returns false if it could not be enabled.</summary>
        public static bool EnableDebugPrivilege()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(),
                                  TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                return false;
            try
            {
                LUID luid;
                if (!LookupPrivilegeValue(null, SE_DEBUG_NAME, out luid))
                    return false;

                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Luid = luid;
                tp.Attributes = SE_PRIVILEGE_ENABLED;

                if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                    return false;

                // AdjustTokenPrivileges reports success even when it assigned nothing.
                return Marshal.GetLastWin32Error() == 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
    }
}
