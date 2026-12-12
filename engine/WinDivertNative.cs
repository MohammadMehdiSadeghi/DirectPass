using System.Runtime.InteropServices;

namespace DirectPassEngine;

internal static unsafe class WinDivertNative
{
    public const int WINDIVERT_LAYER_NETWORK = 0;
    public const int WINDIVERT_LAYER_NETWORK_FORWARD = 1;
    public const int WINDIVERT_LAYER_FLOW = 2;
    public const int WINDIVERT_LAYER_SOCKET = 3;

    public const ulong WINDIVERT_FLAG_SNIFF = 1;
    public const ulong WINDIVERT_FLAG_DROP = 2;
    public const ulong WINDIVERT_FLAG_RECV_ONLY = 4;

    public const byte WINDIVERT_EVENT_SOCKET_BIND = 3;
    public const byte WINDIVERT_EVENT_SOCKET_CONNECT = 4;
    public const byte WINDIVERT_EVENT_SOCKET_CLOSE = 7;

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    public struct WINDIVERT_ADDRESS
    {
        [FieldOffset(0)] public long Timestamp;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public uint Reserved2;

        // Network layer
        [FieldOffset(16)] public uint IfIdx;
        [FieldOffset(20)] public uint SubIfIdx;

        // Socket layer (union at offset 16)
        [FieldOffset(16)] public ulong EndpointId;
        [FieldOffset(24)] public ulong ParentEndpointId;
        [FieldOffset(32)] public uint ProcessId;
        [FieldOffset(36)] public fixed uint LocalAddr[4];
        [FieldOffset(52)] public fixed uint RemoteAddr[4];
        [FieldOffset(68)] public ushort LocalPort;
        [FieldOffset(70)] public ushort RemotePort;
        [FieldOffset(72)] public byte Protocol;

        public byte Layer => (byte)(Flags & 0xFF);
        public byte Event => (byte)((Flags >> 8) & 0xFF);
        public bool Sniffed => (Flags & (1u << 16)) != 0;

        public bool Outbound
        {
            get => (Flags & (1u << 17)) != 0;
            set { if (value) Flags |= (1u << 17); else Flags &= ~(1u << 17); }
        }

        public bool Loopback
        {
            get => (Flags & (1u << 18)) != 0;
            set { if (value) Flags |= (1u << 18); else Flags &= ~(1u << 18); }
        }

        public bool Impostor
        {
            get => (Flags & (1u << 19)) != 0;
            set { if (value) Flags |= (1u << 19); else Flags &= ~(1u << 19); }
        }

        public bool IPv6
        {
            get => (Flags & (1u << 20)) != 0;
            set { if (value) Flags |= (1u << 20); else Flags &= ~(1u << 20); }
        }
    }

    [DllImport("WinDivert.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr WinDivertOpen(string filter, int layer, short priority, ulong flags);

    [DllImport("WinDivert.dll", SetLastError = true)]
    public static extern bool WinDivertRecv(IntPtr handle, byte* pPacket, uint packetLen, out uint pRecvLen, out WINDIVERT_ADDRESS pAddr);

    [DllImport("WinDivert.dll", SetLastError = true)]
    public static extern bool WinDivertSend(IntPtr handle, byte* pPacket, uint packetLen, out uint pSendLen, ref WINDIVERT_ADDRESS pAddr);

    [DllImport("WinDivert.dll", SetLastError = true)]
    public static extern bool WinDivertClose(IntPtr handle);

    [DllImport("WinDivert.dll", SetLastError = true)]
    public static extern bool WinDivertShutdown(IntPtr handle, int how);

    [DllImport("WinDivert.dll", SetLastError = true)]
    public static extern bool WinDivertHelperCalcChecksums(byte* pPacket, uint packetLen, ref WINDIVERT_ADDRESS pAddr, ulong flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    public static string? GetProcessExePath(uint pid)
    {
        if (pid == 0 || pid == 4) return null;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var buf = new char[1024];
            int size = buf.Length;
            if (QueryFullProcessImageNameW(h, 0, buf, ref size) && size > 0)
            {
                return new string(buf, 0, size);
            }
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static uint ReadUInt32Big(byte* p) => (uint)((p[0] << 24) | (p[1] << 16) | (p[2] << 8) | p[3]);
    public static ushort ReadUInt16Big(byte* p) => (ushort)((p[0] << 8) | p[1]);
    public static void WriteUInt32Big(byte* p, uint v) { p[0] = (byte)(v >> 24); p[1] = (byte)(v >> 16); p[2] = (byte)(v >> 8); p[3] = (byte)v; }
    public static void WriteUInt16Big(byte* p, ushort v) { p[0] = (byte)(v >> 8); p[1] = (byte)v; }

    public static uint IpToUInt32Big(System.Net.IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
    }

    public static System.Net.IPAddress UInt32BigToIp(uint ip)
    {
        return new System.Net.IPAddress(new[] { (byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip });
    }
}
