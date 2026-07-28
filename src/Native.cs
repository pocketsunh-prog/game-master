using System;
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
