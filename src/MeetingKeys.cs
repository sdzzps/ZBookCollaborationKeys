using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

internal enum MeetingKey
{
    None,
    Answer,
    HangUp,
    Share
}

internal sealed class MeetingKeys
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RawDevice
    {
        public ushort Page, Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr input, uint command, [Out] byte[] data,
        ref uint size, uint headerSize);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, StringBuilder name, ref uint size);

    private const uint DeviceName = 0x20000007;
    public const int InputMessage = 0x00FF;
    public const int DeviceChangeMessage = 0x00FE;

    // RAWKEYBOARD MakeCode, Flags and VKey, in the order reported by the built-in keyboard.
    private static readonly int[] Answer = {
        Encode(0x38, 0, 0x12), Encode(0x66, 0, 0x7E), Encode(0x5B, 2, 0x5B),
        Encode(0x38, 1, 0x12), Encode(0x66, 1, 0x7E), Encode(0x5B, 3, 0x5B)
    };
    private static readonly int[] HangUp = {
        Encode(0x1D, 0, 0x11), Encode(0x38, 0, 0x12), Encode(0x65, 0, 0x7D),
        Encode(0x1D, 1, 0x11), Encode(0x38, 1, 0x12), Encode(0x65, 1, 0x7D)
    };
    private static readonly int[] Share = {
        Encode(0x1D, 0, 0x11), Encode(0x38, 0, 0x12), Encode(0x6D, 0, 0x85),
        Encode(0x1D, 1, 0x11), Encode(0x38, 1, 0x12), Encode(0x6D, 1, 0x85)
    };

    private readonly byte[] packet = new byte[64];
    private readonly Dictionary<IntPtr, bool> devices = new Dictionary<IntPtr, bool>();
    private readonly Dictionary<IntPtr, Sequence> sequences = new Dictionary<IntPtr, Sequence>();

    private sealed class Sequence
    {
        public int AnswerIndex, HangUpIndex;
        public int ShareIndex;
        public int LastPacket;
    }

    public MeetingKeys(IntPtr window)
    {
        var registrations = new[] { new RawDevice { Page = 1, Usage = 6, Flags = 0x2100, Target = window } };
        if (!RegisterRawInputDevices(registrations, 1, (uint)Marshal.SizeOf(typeof(RawDevice))))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Raw Input 注册失败");
    }

    public void Forget(IntPtr device)
    {
        devices.Remove(device);
        sequences.Remove(device);
    }

    public void CancelPendingShare()
    {
        foreach (Sequence sequence in sequences.Values) sequence.ShareIndex = 0;
    }

    public MeetingKey Read(IntPtr input)
    {
        uint header = (uint)(8 + 2 * IntPtr.Size);
        uint size = (uint)packet.Length;
        uint count = GetRawInputData(input, 0x10000003, packet, ref size, header);
        if (count == uint.MaxValue || count < header + 16 || BitConverter.ToUInt32(packet, 0) != 1)
            return MeetingKey.None;

        var device = new IntPtr(BitConverter.ToInt64(packet, 8));
        if (!IsBuiltIn(device)) return MeetingKey.None;
        Sequence sequence;
        if (!sequences.TryGetValue(device, out sequence))
        {
            sequence = new Sequence();
            sequences.Add(device, sequence);
        }

        int now = Environment.TickCount;
        if (unchecked(now - sequence.LastPacket) > 1500)
        {
            sequence.AnswerIndex = sequence.HangUpIndex = 0;
            sequence.ShareIndex = 0;
        }
        sequence.LastPacket = now;
        int key = Encode(BitConverter.ToUInt16(packet, (int)header),
            BitConverter.ToUInt16(packet, (int)header + 2), BitConverter.ToUInt16(packet, (int)header + 6));
        bool answer = Advance(Answer, ref sequence.AnswerIndex, key);
        bool hangUp = Advance(HangUp, ref sequence.HangUpIndex, key);
        if (Advance(Share, ref sequence.ShareIndex, key)) return MeetingKey.Share;
        return answer ? MeetingKey.Answer : hangUp ? MeetingKey.HangUp : MeetingKey.None;
    }

    private bool IsBuiltIn(IntPtr device)
    {
        if (device == IntPtr.Zero) return false;
        bool known;
        if (devices.TryGetValue(device, out known)) return known;

        uint size = 0;
        if (GetRawInputDeviceInfo(device, DeviceName, null, ref size) == uint.MaxValue || size == 0 || size > 4096)
            return false;
        var name = new StringBuilder((int)size + 1);
        if (GetRawInputDeviceInfo(device, DeviceName, name, ref size) == uint.MaxValue)
            return false;
        bool builtIn = name.ToString().StartsWith(@"\\?\ACPI#HPQ8002#", StringComparison.OrdinalIgnoreCase);
        devices.Add(device, builtIn);
        return builtIn;
    }

    private static int Encode(int scan, int flags, int vk)
    {
        return (scan << 16) | ((flags & 7) << 8) | vk;
    }

    private static bool Advance(int[] pattern, ref int position, int packet)
    {
        if (packet == pattern[position]) position++;
        else position = packet == pattern[0] ? 1 : 0;
        if (position != pattern.Length) return false;
        position = 0;
        return true;
    }
}
