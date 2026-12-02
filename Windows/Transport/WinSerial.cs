using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Astrspire.Core;
using Microsoft.Win32.SafeHandles;

namespace Astrspire.Transport;

public sealed partial class WinSerial : ISerialLink
{
    private const int Pending = 997;
    private const int Aborted = 995;
    private readonly SafeFileHandle handle;
    private readonly FlowControl flow;

    private WinSerial(SafeFileHandle handle, FlowControl flow) => (this.handle, this.flow) = (handle, flow);

    [GeneratedRegex("^COM[1-9][0-9]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PortPattern();

    public static SerialDevice[] Devices()
    {
        var ports = new Guid("4d36e978-e325-11ce-bfc1-08002be10318");
        nint devices = Native.SetupDiGetClassDevs(ref ports, null, 0, 2);
        if (devices == -1) throw Error("无法枚举串口");
        var result = new List<SerialDevice>();
        try
        {
            for (uint index = 0; ; index++)
            {
                var info = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
                if (!Native.SetupDiEnumDeviceInfo(devices, index, ref info))
                {
                    if (Marshal.GetLastWin32Error() == 259) break;
                    throw Error("无法读取串口设备");
                }
                nint key = Native.SetupDiOpenDevRegKey(devices, ref info, 1, 0, 1, 1);
                if (key == -1) continue;
                var name = new StringBuilder(256);
                int status;
                try
                {
                    uint bytes = (uint)name.Capacity * 2;
                    status = Native.RegQueryValueEx(key, "PortName", 0, out _, name, ref bytes);
                }
                finally { Native.RegCloseKey(key); }
                string port = name.ToString().TrimEnd('\0').ToUpperInvariant();
                if (status != 0 || !PortPattern().IsMatch(port)) continue;
                var details = new byte[1024];
                string description = Native.SetupDiGetDeviceRegistryProperty(devices, ref info, 12, out _, details,
                    (uint)details.Length, out uint used)
                    ? Encoding.Unicode.GetString(details, 0, (int)used).TrimEnd('\0') : "";
                string suffix = $" ({port})";
                if (description.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    description = description[..^suffix.Length];
                result.Add(new(port, description, StableIdentity(devices, ref info)));
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(devices); }
        return result.DistinctBy(x => x.Port).OrderBy(x => int.TryParse(x.Port.AsSpan(3), out int n) ? n : int.MaxValue).ToArray();
    }

    private static string? StableIdentity(nint devices, ref DeviceInfo info)
    {
        var instance = new StringBuilder(1024);
        if (!Native.SetupDiGetDeviceInstanceId(devices, ref info, instance, instance.Capacity, out _)) return null;
        string id = instance.ToString();
        var capabilities = new byte[4];
        if (Native.SetupDiGetDeviceRegistryProperty(devices, ref info, 15, out _, capabilities, 4, out _) &&
            (BitConverter.ToUInt32(capabilities) & 0x10) != 0) return id.ToUpperInvariant();

        // USB composite interfaces inherit the verified USB device serial number from their parent.
        if (!id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) return null;
        if (Native.CM_Get_Parent(out uint parent, info.DevInst, 0) != 0) return null;
        var parentId = new StringBuilder(1024);
        if (Native.CM_Get_Device_ID(parent, parentId, parentId.Capacity, 0) != 0) return null;
        string[] parentParts = parentId.ToString().Split('\\');
        string[] parts = id.Split('\\');
        if (parts.Length != 3 || parentParts.Length != 3 ||
            !parentParts[0].Equals("USB", StringComparison.OrdinalIgnoreCase) ||
            !parentParts[1].StartsWith("VID_", StringComparison.OrdinalIgnoreCase) ||
            parentParts[2].Length == 0 || parentParts[2].Contains('&')) return null;
        return (string.Join("\\", parentParts) + "|" + parts[1]).ToUpperInvariant();
    }

    public static WinSerial Open(string port, SerialOptions options)
    {
        if (!PortPattern().IsMatch(port)) throw new IOException("串口名称无效。");
        if (options.Baud <= 0 || options.DataBits is < 5 or > 8 || options.StopBits is < 1 or > 2)
            throw new IOException("串口参数无效。");
        var handle = Native.CreateFile(@"\\.\" + port, 0xc0000000, 0, 0, 3, 0x40000000, 0);
        if (handle.IsInvalid)
        {
            var error = Error($"无法打开 {port}，请检查连接及端口是否被占用");
            handle.Dispose();
            throw error;
        }
        try
        {
            var dcb = new Dcb { Length = Marshal.SizeOf<Dcb>() };
            if (!Native.GetCommState(handle, ref dcb)) throw Error("无法读取串口参数");
            dcb.Baud = (uint)options.Baud;
            dcb.ByteSize = (byte)options.DataBits;
            dcb.Parity = (byte)options.Parity;
            dcb.StopBits = (byte)(options.StopBits == 1 ? 0 : 2);
            dcb.Flags = 1;
            if (options.Parity != Parity.None) dcb.Flags |= 1u << 1;
            if (options.Dtr) dcb.Flags |= 1u << 4;
            if (options.Flow == FlowControl.RtsCts) dcb.Flags |= (1u << 2) | (2u << 12);
            else if (options.Rts) dcb.Flags |= 1u << 12;
            if (!Native.SetCommState(handle, ref dcb)) throw Error("无法设置串口参数");
            var timeouts = new Timeouts { ReadInterval = uint.MaxValue, ReadMultiplier = uint.MaxValue, ReadConstant = 100 };
            if (!Native.SetCommTimeouts(handle, ref timeouts)) throw Error("无法设置串口超时");
            return new(handle, options.Flow);
        }
        catch { handle.Dispose(); throw; }
    }

    public ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken cancellation) =>
        new(Task.Run(() => Transfer(bytes, false, cancellation), cancellation));

    public ValueTask<int> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation) =>
        new(Task.Run(() => Transfer(bytes, true, cancellation), cancellation));

    private unsafe int Transfer(ReadOnlyMemory<byte> bytes, bool write, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset);
        using var pinned = bytes.Pin();
        var request = new Overlapped { Event = ready.SafeWaitHandle.DangerousGetHandle() };
        nint operation = (nint)(&request);
        bool complete = write
            ? Native.WriteFile(handle, (nint)pinned.Pointer, bytes.Length, out uint count, operation)
            : Native.ReadFile(handle, (nint)pinned.Pointer, bytes.Length, out count, operation);
        if (complete) return (int)count;
        int code = Marshal.GetLastWin32Error();
        if (code != Pending) throw Error(write ? "串口写入失败" : "串口读取失败", code);

        using var cancel = cancellation.UnsafeRegister(_ => Native.CancelIoEx(handle, operation), null);
        if (Native.GetOverlappedResult(handle, operation, out count, true)) return (int)count;
        code = Marshal.GetLastWin32Error();
        if (code == Aborted && cancellation.IsCancellationRequested)
        {
            if (count > 0) return (int)count;
            cancellation.ThrowIfCancellationRequested();
        }
        throw Error(write ? "串口写入失败" : "串口读取失败", code);
    }

    public void SetLines(bool dtr, bool rts)
    {
        if (!Native.EscapeCommFunction(handle, dtr ? 5u : 6u)) throw Error("无法设置 DTR");
        if (flow == FlowControl.None && !Native.EscapeCommFunction(handle, rts ? 3u : 4u)) throw Error("无法设置 RTS");
    }

    public ValueTask DisposeAsync()
    {
        handle.Dispose();
        return ValueTask.CompletedTask;
    }

    private static IOException Error(string message, int? code = null)
    {
        var error = new Win32Exception(code ?? Marshal.GetLastWin32Error());
        return new IOException($"{message}（{error.NativeErrorCode}）：{error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public int Size; public Guid Class; public uint DevInst; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Timeouts { public uint ReadInterval, ReadMultiplier, ReadConstant, WriteMultiplier, WriteConstant; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Overlapped { public nint Internal, InternalHigh; public uint Offset, OffsetHigh; public nint Event; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public int Length;
        public uint Baud, Flags;
        public ushort Reserved, XonLimit, XoffLimit;
        public byte ByteSize, Parity, StopBits, Xon, Xoff, Error, Eof, Event;
        public ushort Reserved1;
    }

    private static class Native
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint attributes, uint disposition, uint flags, nint template);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetCommState(SafeFileHandle handle, ref Dcb dcb);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetCommState(SafeFileHandle handle, ref Dcb dcb);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetCommTimeouts(SafeFileHandle handle, ref Timeouts timeouts);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool EscapeCommFunction(SafeFileHandle handle, uint operation);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool ReadFile(SafeFileHandle handle, nint data, int size, out uint count, nint request);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool WriteFile(SafeFileHandle handle, nint data, int size, out uint count, nint request);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CancelIoEx(SafeFileHandle handle, nint request);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetOverlappedResult(SafeFileHandle handle, nint request, out uint count, bool wait);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern nint SetupDiGetClassDevs(ref Guid id, string? enumerator, nint parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)] public static extern bool SetupDiEnumDeviceInfo(nint list, uint index, ref DeviceInfo info);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern nint SetupDiOpenDevRegKey(nint list, ref DeviceInfo info, uint scope, uint profile, uint type, uint access);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)]
        public static extern bool SetupDiGetDeviceRegistryProperty(nint list, ref DeviceInfo info, uint property, out uint type, byte[] data, uint size, out uint used);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstanceIdW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool SetupDiGetDeviceInstanceId(nint list, ref DeviceInfo info, StringBuilder data, int size, out uint used);
        [DllImport("setupapi.dll", SetLastError = true)] public static extern bool SetupDiDestroyDeviceInfoList(nint list);
        [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode)]
        public static extern int RegQueryValueEx(nint key, string name, nint reserved, out uint type, StringBuilder data, ref uint size);
        [DllImport("advapi32.dll")] public static extern int RegCloseKey(nint key);
        [DllImport("cfgmgr32.dll")] public static extern int CM_Get_Parent(out uint parent, uint device, uint flags);
        [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_IDW", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_ID(uint device, StringBuilder id, int length, uint flags);
    }
}
