using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FMOpenEditor.Core.Memory;

/// <summary>Reads and writes the memory of a running process through the Win32 API.</summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessMemory : IMemoryAccess, IRemoteCodeExecutor, IDisposable
{
    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessQueryInformation = 0x0400;

    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint WritableMask = 0x04 | 0x08 | 0x40 | 0x80; // READWRITE, WRITECOPY, EXECUTE_READWRITE, EXECUTE_WRITECOPY
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitTimeout = 0x00000102;
    private const int ParamAreaSize = 0x40;
    private const int StubPageSize = 0x1000;

    private readonly nint _handle;

    public int ProcessId { get; }
    public bool CanExecuteRemoteCode { get; }

    public ProcessMemory(int processId)
    {
        ProcessId = processId;
        var baseAccess = ProcessVmRead | ProcessVmWrite | ProcessVmOperation | ProcessQueryInformation;
        _handle = OpenProcess(baseAccess | ProcessCreateThread, false, processId);
        if (_handle != 0)
        {
            CanExecuteRemoteCode = true;
            return;
        }
        // Fall back to read/write-only access if remote thread creation is denied by policy.
        _handle = OpenProcess(baseAccess, false, processId);
        if (_handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not open process {processId}.");
    }

    public unsafe bool Read(nint address, Span<byte> buffer)
    {
        fixed (byte* p = buffer)
        {
            return ReadProcessMemory(_handle, address, (nint)p, buffer.Length, out var read) && read == buffer.Length;
        }
    }

    public unsafe bool Write(nint address, ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            return WriteProcessMemory(_handle, address, (nint)p, data.Length, out var written) && written == data.Length;
        }
    }

    public IEnumerable<MemoryRegion> Regions()
    {
        nint address = 0;
        var size = Marshal.SizeOf<MemoryBasicInformation>();
        while (VirtualQueryEx(_handle, address, out var info, size) == size)
        {
            if (info.State == MemCommit && (info.Protect & (PageGuard | PageNoAccess)) == 0 && info.Protect != 0)
            {
                yield return new MemoryRegion(info.BaseAddress, (long)info.RegionSize, (info.Protect & WritableMask) != 0);
            }
            var next = info.BaseAddress + (nint)info.RegionSize;
            if (next <= address) break;
            address = next;
        }
    }

    public RemoteCallResult ExecuteRemoteStub(ReadOnlySpan<byte> paramBlock, ReadOnlySpan<byte> code, TimeSpan timeout)
    {
        if (!CanExecuteRemoteCode)
            return new RemoteCallResult(false, 0, [], "Process handle does not have remote thread execution permission.");
        if (paramBlock.Length > ParamAreaSize)
            throw new ArgumentOutOfRangeException(nameof(paramBlock), $"Parameter block must be at most {ParamAreaSize} bytes.");
        if (code.Length == 0 || ParamAreaSize + code.Length > StubPageSize)
            throw new ArgumentOutOfRangeException(nameof(code), "Remote stub code does not fit within a single memory page.");

        var page = VirtualAllocEx(_handle, 0, StubPageSize, MemCommit | MemReserve, PageExecuteReadWrite);
        if (page == 0)
            return new RemoteCallResult(false, 0, [], $"VirtualAllocEx failed (Win32 error {Marshal.GetLastWin32Error()}).");

        nint thread = 0;
        var canFreePage = true;
        try
        {
            var payload = new byte[ParamAreaSize + code.Length];
            paramBlock.CopyTo(payload);
            code.CopyTo(payload.AsSpan(ParamAreaSize));
            if (!Write(page, payload))
                return new RemoteCallResult(false, 0, [], $"Could not write remote stub to 0x{page:X}.");
            FlushInstructionCache(_handle, page + ParamAreaSize, (nuint)code.Length);

            thread = CreateRemoteThread(_handle, 0, 0, page + ParamAreaSize, page, 0, out _);
            if (thread == 0)
                return new RemoteCallResult(false, 0, [], $"CreateRemoteThread failed (Win32 error {Marshal.GetLastWin32Error()}).");

            var waitMs = (uint)Math.Clamp(timeout.TotalMilliseconds, 100, 30_000);
            var wait = WaitForSingleObject(thread, waitMs);
            if (wait != WaitObject0)
            {
                // Never free the executable page if the remote thread is still executing inside it.
                canFreePage = false;
                var why = wait == WaitTimeout
                    ? $"Timed out after {waitMs} ms waiting for Football Manager to finish the engine call."
                    : $"WaitForSingleObject failed (result 0x{wait:X}, Win32 error {Marshal.GetLastWin32Error()}).";
                return new RemoteCallResult(false, 0, [], why);
            }

            GetExitCodeThread(thread, out var exitCode);
            var output = new byte[paramBlock.Length];
            if (output.Length > 0) Read(page, output);
            return new RemoteCallResult(true, exitCode, output);
        }
        finally
        {
            if (thread != 0) CloseHandle(thread);
            if (canFreePage) VirtualFreeEx(_handle, page, 0, MemRelease);
        }
    }

    public void Dispose() => CloseHandle(_handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public uint PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, nint buffer, nint size, out nint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(nint process, nint address, nint buffer, nint size, out nint written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualQueryEx(nint process, nint address, out MemoryBasicInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(nint process, nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushInstructionCache(nint process, nint baseAddress, nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateRemoteThread(nint process, nint threadAttributes, nuint stackSize,
        nint startAddress, nint parameter, uint creationFlags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(nint thread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}
